using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Tools.GlobalTest;

/// <summary>只在 IsolationProbe 验证过的临时数据库上执行。由宿主脚本负责控制本轮进程。</summary>
internal static class RecoveryProbe
{
    private static async Task SignalAsync(string phase)
    {
        var dir = Environment.GetEnvironmentVariable("MMO_GT_RECOVERY_DIR");
        if (!Directory.Exists(dir)) throw new InvalidOperationException("Missing test coordinator");
        string path = Path.Combine(dir, phase);
        await File.WriteAllTextAsync(path + ".ready", phase);
        var clock = Stopwatch.StartNew();
        while (!File.Exists(path + ".done"))
        {
            if (clock.Elapsed.TotalSeconds > 35) throw new TimeoutException(phase);
            await Task.Delay(100);
        }
        Console.WriteLine($"FAULT phase={phase} elapsedMs={clock.ElapsedMilliseconds}");
    }

    private static async Task CheckHealthAsync(bool ready)
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri("http://127.0.0.1:8080/"),
            Timeout = TimeSpan.FromSeconds(2)
        };
        var expected = ready ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable;
        var clock = Stopwatch.StartNew();
        while (true)
        {
            using var live = await client.GetAsync("live");
            using var state = await client.GetAsync("ready");
            if (live.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException("Login not live");
            if (state.StatusCode == expected)
            {
                Console.WriteLine($"HEALTH live=200 ready={(int)expected}");
                return;
            }
            if (clock.Elapsed.TotalSeconds > 10) throw new TimeoutException($"Unexpected readiness {state.StatusCode}");
            await Task.Delay(250);
        }
    }

    public static async Task<int> RunAsync(MySqlConnection conn, TestClient player)
    {
        using var cmd = conn.CreateCommand();
        cmd.Parameters.AddWithValue("@pid", player.PlayerId);
        async Task<long> Read(string sql)
        {
            cmd.CommandText = sql;
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        var order = new ReqShopBuy { OrderId = "recovery", Tid = 5009, Num = 1 };
        async Task<ResShopBuy> Buy(TestClient client)
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                var result = await client.CallAsync<ResShopBuy>(Msg.ReqShopBuy, order, 5000);
                if (result?.Code == 0) return result;
                await Task.Delay(500);
            }
            throw new InvalidOperationException("Order did not recover");
        }

        long initial;
        using (var tx = await conn.BeginTransactionAsync())
        {
            cmd.Transaction = tx;
            initial = await Read("SELECT ucoin FROM player WHERE id=@pid FOR UPDATE");
            var buying = player.CallAsync<ResShopBuy>(Msg.ReqShopBuy, order);
            var clock = Stopwatch.StartNew();
            while (await Read(@"SELECT COUNT(*) FROM performance_schema.data_lock_waits w
JOIN performance_schema.threads t ON w.BLOCKING_THREAD_ID=t.THREAD_ID WHERE t.PROCESSLIST_ID=CONNECTION_ID()") == 0)
            {
                if (clock.ElapsedMilliseconds > 1600) throw new TimeoutException("No pending asset transaction");
                await Task.Delay(10);
            }
            await SignalAsync("before-commit");
            await tx.RollbackAsync();
            cmd.Transaction = null;
            await buying;
        }

        var first = await Buy(player);
        if (first.Cost <= 0 || await Read("SELECT ucoin FROM player WHERE id=@pid") != initial - first.Cost)
            throw new InvalidOperationException("Incorrect debit after rollback and replay");
        // 在高价值拾取完成持久化预留、尚未调用 Base 的窗口退出场景进程。
        using var data = RpcClient.ForEndpoint("data", "127.0.0.1", 7203);
        string command = "rw-pick-" + Guid.NewGuid().ToString("N");
        var reserved = await data.CallAsync(RpcMethod.DataReservePickup,
            new RpcGrantRewardReq { Tid = 5008, Num = 1, Reason = "monster_drop" },
            opId: RpcCodec.MakeOpId(player.PlayerId, 0, "pickup-recovery"), commandId: command);
        if (reserved.Code != 0) throw new InvalidOperationException("Pickup reservation failed");
        cmd.Parameters.AddWithValue("@pickup", command);
        if (await Read("SELECT COUNT(*) FROM reward_order WHERE commandId=@pickup AND status=0") != 1)
            throw new InvalidOperationException("Missing pickup order");
        var recovery = Stopwatch.StartNew();
        await SignalAsync("after-commit");
        var replay = await Buy(player);
        if (replay.Cost != first.Cost || replay.Coin != first.Coin)
            throw new InvalidOperationException("Replayed order result changed");
        while (await Read("SELECT COUNT(*) FROM reward_order WHERE commandId=@pickup AND status=1") != 1)
        {
            if (recovery.Elapsed.TotalSeconds > 45) throw new TimeoutException("Pending pickup not recovered");
            await Task.Delay(250);
        }
        Console.WriteLine($"FAULT pickupRecoveredMs={recovery.ElapsedMilliseconds}");
        if (await Read("SELECT COUNT(*) FROM item_log WHERE playerId=@pid AND commandId=@pickup AND deltaNum=1 AND tid=5008") != 1)
            throw new InvalidOperationException("Wrong number of grants");

        await CheckHealthAsync(true);
        await SignalAsync("redis-down");
        await CheckHealthAsync(false);
        // 连续三轮超过每会话 8 条普通业务容量，要求拒绝显式返回且不得先扣款再报错。
        var unavailableClock = Stopwatch.StartNew();
        for (int wave = 0; wave < 3; wave++)
        {
            var blocked = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
                player.CallAsync<ResShopBuy>(Msg.ReqShopBuy,
                    new ReqShopBuy { OrderId = $"offline-{wave}-{i}", Tid = 5009, Num = 1 }, 10000)));
            if (blocked.Any(r => r == null || r.Code == 0))
                throw new InvalidOperationException($"Unverified purchase or missing rejection during Redis outage, wave={wave}");
        }
        if (await Read("SELECT COUNT(*) FROM asset_command WHERE playerId=@pid AND commandId LIKE 'shop-offline-%'") != 0)
            throw new InvalidOperationException("Unverified requests reached asset processing");
        Console.WriteLine($"FAULT outageRejected=36 elapsedMs={unavailableClock.ElapsedMilliseconds}");
        await SignalAsync("redis-up");
        await CheckHealthAsync(true);
        using var reconnected = new TestClient(player.Name, 8080);
        if (!await reconnected.ConnectAsync() || reconnected.PlayerId != player.PlayerId || reconnected.Position.WorldId <= 0)
            throw new InvalidOperationException("Login after Redis restart failed");
        await Buy(reconnected);
        if (await Read("SELECT COUNT(*) FROM shop_order WHERE pid=@pid") != 1 ||
            await Read("SELECT COUNT(*) FROM asset_command WHERE playerId=@pid AND method=1026") != 1 ||
            await Read("SELECT ucoin FROM player WHERE id=@pid") != initial - first.Cost ||
            await Read("SELECT COUNT(*) FROM reward_order WHERE pid=@pid AND status=0") != 0)
            throw new InvalidOperationException("Ledger changed across recovery");
        Console.WriteLine($"RECOVERY pid={player.PlayerId} charges=1 pickups=1 pending=0");
        return 0;
    }
}
