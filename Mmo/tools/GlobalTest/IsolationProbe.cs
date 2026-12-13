using System;
using System.Diagnostics;
using System.Linq;
using System.IO;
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
    public static async Task<int> RunAsync(string mode)
    {
        var db = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MMO_MYSQL"));
        if (db.Server != "127.0.0.1" || db.Database != "mmo_stack" || db.Port != 14876 ||
            Environment.GetEnvironmentVariable("MMO_DEBUG") != "1")
            throw new InvalidOperationException("Expected isolated test worker");

        using var conn = new MySqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT @@datadir";
        string path = (string)await cmd.ExecuteScalarAsync();
        if (!string.Equals(path.TrimEnd('\\', '/'), Environment.GetEnvironmentVariable("MMO_GT_TMPDIR"),
            StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Wrong MySQL instance");

        using var player = new TestClient(mode.TrimStart('-').Replace("-", "") + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 8080);
        if (!await player.ConnectAsync() || player.Position.WorldId <= 0)
            throw new InvalidOperationException("Probe failed to enter scene");
        using var funding = RpcClient.ForEndpoint("base", "127.0.0.1", 7201);
        var seed = await funding.CallAsync(RpcMethod.AddCoin,
            new RpcAddCoinReq { Delta = 1000, Reason = "probe" },
            opId: RpcCodec.MakeOpId(player.PlayerId, 0, Guid.NewGuid().ToString("N")));
        if (seed.Code != 0 || RpcCodec.Deserialize<RpcAck>(seed.Payload).Code != 0)
            throw new InvalidOperationException("Funding failed");

        if (mode == "--asset-probe") return await AssetProbe.RunAsync(funding, player.PlayerId);
        if (mode == "--dual-probe") return await DualProbe.RunAsync(conn, player);
        if (mode == "--recovery-probe") return await RecoveryProbe.RunAsync(conn, player);
        if (mode == "--bid-probe") return await BidAsync(conn, player);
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
    // 确认请求进入待核对且 Data 在等买家行锁，随后释放锁，验证按原命令恢复。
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
        var extra = await seller.CallAsync<RpcAck>(Msg.ReqDebugGrantItem, new RpcAddItemReq { Tid = 5004, Num = 1 });
        inventory = await seller.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var second = inventory?.Items?.FirstOrDefault(it => it.Tid == 5004);
        if (extra?.Code != 0 || second == null) throw new InvalidOperationException("Missing second item");
        var sell = new ReqAuctionSell { InstanceId = second.InstanceId, Price = 200, OrderId = "restart-listing" };
        using var recipient = new TestClient("mail" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 8080);
        if (!await recipient.ConnectAsync()) throw new InvalidOperationException("Recipient login failed");
        foreach (var amount in new[] { 3, 7 })
        {
            var send = await buyer.CallAsync<ResMail>(Msg.ReqMailSend,
                new ReqMailSend { ToPid = recipient.PlayerId, Title = "重启回放", Coin = amount });
            if (send?.Code != 0) throw new InvalidOperationException("Missing batch mail");
        }
        var batch = new ReqMailClaimAll { OrderId = "restart-claims" };

        using var tx = await conn.BeginTransactionAsync();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@pid", buyer.PlayerId);
        cmd.CommandText = "SELECT ucoin FROM player WHERE id=@pid FOR UPDATE";
        long initial = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        cmd.Parameters.AddWithValue("@seller", seller.PlayerId);
        cmd.CommandText = "SELECT id FROM player WHERE id=@seller FOR UPDATE";
        await cmd.ExecuteScalarAsync();
        cmd.Parameters.AddWithValue("@recipient", recipient.PlayerId);
        cmd.CommandText = "SELECT ucoin FROM player WHERE id=@recipient FOR UPDATE";
        long recipientBefore = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        var clock = Stopwatch.StartNew();
        var pendingClaim = recipient.CallAsync<ResMail>(Msg.ReqMailClaimAll, batch, 8000);
        var pendingSale = seller.CallAsync<ResAuction>(Msg.ReqAuctionSell, sell, 8000);
        var originalBid = new ReqAuctionBid { AuctionId = listing.AuctionId, Price = 100, OrderId = "restart-bid" };
        var response = await buyer.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, originalBid);
        // Base 会为查单预留时间，不能再由等待秒数推断提交状态。
        cmd.Parameters.AddWithValue("@bidAuction", listing.AuctionId);
        cmd.CommandText = @"SELECT COUNT(*) FROM bid_order WHERE auctionId=@bidAuction AND pid=@pid
AND price=100 AND status=0 AND EXISTS (
 SELECT 1 FROM performance_schema.data_lock_waits w
 JOIN performance_schema.threads t ON w.BLOCKING_THREAD_ID=t.THREAD_ID
 JOIN performance_schema.data_locks l ON l.ENGINE_LOCK_ID=w.REQUESTING_ENGINE_LOCK_ID AND l.ENGINE=w.ENGINE
 WHERE t.PROCESSLIST_ID=CONNECTION_ID() AND l.OBJECT_NAME='player'
 AND l.INDEX_NAME='PRIMARY' AND l.LOCK_DATA=CAST(@pid AS CHAR))";
        if (response?.Code != 503 || Convert.ToInt64(await cmd.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException($"Expected one unresolved bid blocked on buyer row, code={response?.Code}");
        Console.WriteLine($"PROBE bidPendingMs={clock.ElapsedMilliseconds} auction={listing.AuctionId} locked=true");
        var uncertain = await pendingSale;
        if (uncertain == null || uncertain.Code == 0)
            throw new InvalidOperationException("Did not reproduce unconfirmed listing");
        var claim = await pendingClaim;
        if (claim?.Code != 503 || claim.OrderId != batch.OrderId)
            throw new InvalidOperationException($"Did not reproduce pending claim code={claim?.Code}");
        string marker = Environment.GetEnvironmentVariable("MMO_GT_TRADE_RESTART");
        if (!string.IsNullOrWhiteSpace(marker))
        {
            // 测试脚本仅操作它启动的 Trade 进程。在新进程读到未决单以前，不释放这笔扣款的行锁。
            await File.WriteAllTextAsync(marker + ".ready", listing.AuctionId.ToString());
            clock.Restart();
            while (!File.Exists(marker + ".done"))
            {
                if (clock.Elapsed.TotalSeconds > 14) throw new TimeoutException("Trade restart handshake failed");
                await Task.Delay(50);
            }
        }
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
        var replayBid = await buyer.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, originalBid);
        if (replayBid?.Code != 0 || replayBid.OrderId != originalBid.OrderId || replayBid.CurBid != 100 || replayBid.MinNext != 105)
            throw new InvalidOperationException("Bid replay failed after recovery");
        cmd.CommandText = @"SELECT COUNT(*) FROM player p JOIN asset_command a ON p.id=a.playerId
WHERE p.id=@pid AND p.ucoin=@balance AND a.method=1027 AND a.resultCode=0";
        cmd.Parameters.AddWithValue("@balance", initial - 100);
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException("Incorrect bid charge or receipt count");
        cmd.CommandText = @"SELECT COUNT(*) FROM bid_order b JOIN asset_command a
ON a.commandId=b.commandId AND a.playerId=b.pid WHERE b.auctionId=@lot AND b.status=1 AND a.resultCode=0";
        cmd.Parameters.AddWithValue("@lot", listing.AuctionId);
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException("Bid intent did not complete exactly once");
        long bidMs = clock.ElapsedMilliseconds;
        while (true)
        {
            var page = await buyer.CallAsync<ResAuction>(Msg.ReqAuctionList, new ReqAuctionList { Page = 1, PageSize = 100 });
            if (page?.Items?.Any(it => it.InstanceId == second.InstanceId && it.Price == 200) == true) break;
            if (clock.Elapsed.TotalSeconds > 25) throw new TimeoutException("Pending listing not restored");
            await Task.Delay(300);
        }
        var replay = await seller.CallAsync<ResAuction>(Msg.ReqAuctionSell, sell);
        if (replay?.Code != 0 || replay.OrderId != sell.OrderId) throw new InvalidOperationException("Listing replay failed");
        cmd.Parameters.AddWithValue("@item", second.InstanceId);
        cmd.Parameters.AddWithValue("@auction", replay.AuctionId);
        cmd.CommandText = @"SELECT COUNT(*) FROM auction WHERE instanceId=@item AND sellerPid=@seller
AND NOT EXISTS (SELECT 1 FROM item_instance WHERE id=@item)";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException("Listing and inventory do not agree");
        cmd.CommandText = @"SELECT COUNT(*) FROM trade_order t JOIN item_log l ON t.commandId=l.commandId AND t.pid=l.playerId
WHERE t.pid=@seller AND t.auctionId=@auction AND t.status=1 AND l.instanceId=@item AND l.deltaNum<0";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) != 1) throw new InvalidOperationException("Escrow ledger mismatch");
        long listingMs = clock.ElapsedMilliseconds;
        cmd.CommandText = @"SELECT COUNT(*) FROM trade_order WHERE pid=@recipient AND claimOrderId='restart-claims' AND status=1";
        while (Convert.ToInt64(await cmd.ExecuteScalarAsync()) != 2)
        {
            if (clock.Elapsed.TotalSeconds > 30) throw new TimeoutException("Claim batch not restored");
            await Task.Delay(200);
        }
        var replayClaim = await recipient.CallAsync<ResMail>(Msg.ReqMailClaimAll, batch);
        cmd.CommandText = "SELECT ucoin FROM player WHERE id=@recipient";
        if (replayClaim?.Code != 0 || replayClaim.ClaimedCount != 2 || replayClaim.ClaimedCoin != 10 ||
            Convert.ToInt64(await cmd.ExecuteScalarAsync()) != recipientBefore + 10)
            throw new InvalidOperationException("Batch recovery / replay mismatch");
        Console.WriteLine($"PROBE claimRecoveredMs={clock.ElapsedMilliseconds} count=2 coin=10");
        Console.WriteLine($"PROBE listingRecoveredMs={listingMs} auction={replay.AuctionId} escrows=1");
        Console.WriteLine($"PROBE bidRecoveredMs={bidMs} auction={listing.AuctionId} charges=1");
        return 0;
    }
}
