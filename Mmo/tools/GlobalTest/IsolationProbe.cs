using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Tools.GlobalTest;

/// <summary>仅由 test-isolated.ps1 在独立实例上启用。持有新建玩家的行锁，观察同会话实时指令和停服落点。</summary>
internal static class IsolationProbe
{
    public static async Task<int> RunAsync(bool bid)
    {
        var db = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MMO_MYSQL"));
        if (db.Server != "127.0.0.1" || db.Database != "mmo_stack" || db.Port != 49876 ||
            Environment.GetEnvironmentVariable("MMO_DEBUG") != "1")
            throw new InvalidOperationException("Expected isolated test worker");

        using var conn = new MySqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT @@datadir";
        string path = (string)await cmd.ExecuteScalarAsync();
        if (!string.Equals(path.TrimEnd('\\', '/'), Environment.GetEnvironmentVariable("MMO_GT_TMPDIR"),
            StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Wrong MySQL instance");

        using var player = new TestClient((bid ? "bidprobe" : "probe") + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 8080);
        if (!await player.ConnectAsync() || player.Position.WorldId <= 0)
            throw new InvalidOperationException("Probe failed to enter scene");
        using var funding = RpcClient.ForEndpoint("base", "127.0.0.1", 7201);
        var seed = await funding.CallAsync(RpcMethod.AddCoin,
            new RpcAddCoinReq { Delta = 1000, Reason = "probe" },
            opId: RpcCodec.MakeOpId(player.PlayerId, 0, Guid.NewGuid().ToString("N")));
        if (seed.Code != 0 || RpcCodec.Deserialize<RpcAck>(seed.Payload).Code != 0)
            throw new InvalidOperationException("Funding failed");

        if (bid) return await BidAsync(conn, player);
        using var tx = await conn.BeginTransactionAsync();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT posVersion FROM player WHERE id=@pid FOR UPDATE";
        cmd.Parameters.AddWithValue("@pid", player.PlayerId);
        long before = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        var buy = player.CallAsync<ResShopBuy>(Msg.ReqShopBuy, new ReqShopBuy { Tid = 5009, Num = 1, OrderId = "probe" });

        // 确认 Data 确实阻塞在当前连接持有的锁上，再计时。
        cmd.CommandText = @"SELECT COUNT(*) FROM performance_schema.data_lock_waits w
JOIN performance_schema.threads t ON w.BLOCKING_THREAD_ID=t.THREAD_ID WHERE t.PROCESSLIST_ID=CONNECTION_ID()";
        var clock = Stopwatch.StartNew();
        while (Convert.ToInt64(await cmd.ExecuteScalarAsync()) == 0)
        {
            if (clock.ElapsedMilliseconds > 1200) throw new TimeoutException("No shop lock wait observed");
            await Task.Delay(10);
        }
        var start = player.Position;
        clock.Restart();
        var move = player.CallAsync<ResMoveTo>(Msg.ReqMoveTo,
            new ReqMoveTo { X = start.X + (start.X < 50 ? 4 : -4), Z = start.Z }, 900);
        var pickup = player.CallAsync<ResPickup>(Msg.ReqPickup, new ReqPickup { DropWorldId = long.MaxValue }, 900);
        await Task.WhenAll(move, pickup);
        if (buy.IsCompleted || move.Result?.WorldId != start.WorldId || pickup.Result?.Code != ErrorCode.NotFound)
            throw new InvalidOperationException($"Realtime blocked or wrong response move={move.Result?.WorldId} pickup={pickup.Result?.Code}");
        Console.WriteLine($"PROBE realtimeMs={clock.ElapsedMilliseconds} shopStillBlocked=true pid={player.PlayerId}");
        await tx.RollbackAsync();
        cmd.Transaction = null;
        if ((await buy)?.Code != 0) throw new InvalidOperationException("Purchase failed after lock release");

        // 保持 TCP 连接，直到场景服自动摘线、排空，验证最终位置已经实际写入。
        cmd.CommandText = "SELECT posVersion FROM player WHERE id=@pid";
        clock.Restart();
        while (Convert.ToInt64(await cmd.ExecuteScalarAsync()) <= before)
        {
            if (clock.Elapsed.TotalSeconds > 30) throw new TimeoutException("Position not saved during drain");
            await Task.Delay(250);
        }
        cmd.CommandText = "SELECT posX FROM player WHERE id=@pid";
        float saved = Convert.ToSingle(await cmd.ExecuteScalarAsync());
        if (Math.Abs(saved - start.X) < 0.1f) throw new InvalidOperationException("Position did not move");
        Console.WriteLine($"PROBE saved=true posX={saved} initialX={start.X}");
        return 0;
    }
    // 让第一笔出价同时超过提交和查单预算，随后释放锁，等待 Trade 按原命令恢复。
    private static async Task<int> BidAsync(MySqlConnection conn, TestClient buyer)
    {
        using var seller = new TestClient("seller" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 8080);
        if (!await seller.ConnectAsync()) throw new InvalidOperationException("Seller login failed");
        var gift = await seller.CallAsync<RpcAck>(Msg.ReqDebugGrantItem, new RpcAddItemReq { Tid = 5004, Num = 1 });
        var inventory = await seller.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var item = inventory?.Items?.FirstOrDefault(it => it.Tid == 5004);
        if (gift?.Code != 0 || item == null) throw new InvalidOperationException("Missing sale item");
        var listing = await seller.CallAsync<ResAuction>(Msg.ReqAuctionSell, new ReqAuctionSell
        {
            InstanceId = item.InstanceId, Tid = item.Tid, Num = 1, Mode = 1, Price = 100, DurationSeconds = 120
        });
        if (listing?.Code != 0) throw new InvalidOperationException("Listing failed");

        using var tx = await conn.BeginTransactionAsync();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@pid", buyer.PlayerId);
        cmd.CommandText = "SELECT ucoin FROM player WHERE id=@pid FOR UPDATE";
        long initial = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        var clock = Stopwatch.StartNew();
        var response = await buyer.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid,
            new ReqAuctionBid { AuctionId = listing.AuctionId, Price = 100 });
        if (response == null || response.Code == 0 || clock.ElapsedMilliseconds < 2400)
            throw new InvalidOperationException($"Did not reproduce ambiguous bid, code={response?.Code}");
        await tx.RollbackAsync();
        cmd.Transaction = null;
        clock.Restart();
        while (true)
        {
            var page = await seller.CallAsync<ResAuction>(Msg.ReqAuctionList, new ReqAuctionList { Page = 1, PageSize = 100 });
            if (page?.Items?.Any(it => it.AuctionId == listing.AuctionId && it.CurBid == 100 && it.BidCount == 1) == true) break;
            if (clock.Elapsed.TotalSeconds > 21) throw new TimeoutException("Auction not released after delayed commit");
            await Task.Delay(300);
        }
        cmd.CommandText = @"SELECT COUNT(*) FROM player p JOIN asset_command a ON p.id=a.playerId
WHERE p.id=@pid AND p.ucoin=@balance AND a.method=1027 AND a.resultCode=0";
        cmd.Parameters.AddWithValue("@balance", initial - 100);
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException("Incorrect bid charge or receipt count");
        Console.WriteLine($"PROBE bidRecoveredMs={clock.ElapsedMilliseconds} auction={listing.AuctionId} charges=1");
        return 0;
    }
}
