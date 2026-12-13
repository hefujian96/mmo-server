using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Mmo.Game.Items;
using Mmo.Server.Core.Base;
using Mmo.Server.Data;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.SelfTest;

// 只在测试脚本新建、尚未启动游戏服务的独立实例上测量。MySQL 的行锁计数器属于整个实例。
internal static class DatabaseProfile
{
    private const int Samples = 128;
    private const int Warmup = 16;

    internal static async Task<MySqlConnection> OpenIsolatedAsync()
    {
        var db = new MySqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MMO_SELFTEST_MYSQL"));
        if (db.Server != "127.0.0.1" || db.Port != 14876 || db.Database != "mmo_regression" || !PerfStats.Enabled)
            throw new InvalidOperationException("Expected an isolated profile worker");
        var observer = new MySqlConnection(db.ConnectionString);
        try
        {
            await observer.OpenAsync();
            using var cmd = observer.CreateCommand();
            cmd.CommandText = "SELECT @@datadir";
            string path = (string)await cmd.ExecuteScalarAsync();
            if (!string.Equals(path.TrimEnd('\\', '/'), Environment.GetEnvironmentVariable("MMO_GT_TMPDIR"),
                StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected database directory");
            return observer;
        }
        catch { observer.Dispose(); throw; }
    }

    internal static async Task<(long Waits, long Milliseconds)> ReadCounters(MySqlCommand cmd)
    {
        cmd.CommandText = @"SELECT
MAX(IF(VARIABLE_NAME='Innodb_row_lock_waits',VARIABLE_VALUE,NULL)),
MAX(IF(VARIABLE_NAME='Innodb_row_lock_time',VARIABLE_VALUE,NULL))
FROM performance_schema.global_status WHERE VARIABLE_NAME IN ('Innodb_row_lock_waits','Innodb_row_lock_time')";
        using var row = await cmd.ExecuteReaderAsync();
        if (!await row.ReadAsync() || row.IsDBNull(0) || row.IsDBNull(1))
            throw new InvalidOperationException("Missing MySQL lock counters");
        return (Convert.ToInt64(row[0]), Convert.ToInt64(row[1]));
    }

    public static async Task<int> RunAsync(string mode)
    {
        int scenario = Array.IndexOf(new[] { "batch", "asset", "batch-blocked", "asset-blocked" }, mode);
        if (scenario < 0) throw new ArgumentException("Unknown database profile");
        using var observer = await OpenIsolatedAsync();
        using var cmd = observer.CreateCommand();
        var db = new MySqlConnectionStringBuilder(observer.ConnectionString);

        bool asset = scenario % 2 != 0, blocked = scenario >= 2;
        long pid = 92100000 + scenario;
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.CommandText = @"INSERT INTO player
(id,accountId,name,job,level,exp,hp,maxHp,mp,maxMp,ucoin,mapId,posX,posZ,updatedAt)
VALUES(@pid,@pid,CONCAT('profile',@pid),1,1,0,100,100,100,100,0,1,0,0,UNIX_TIMESTAMP())";
        await cmd.ExecuteNonQueryAsync();
        using var writer = new MySqlDataWriter(db.ConnectionString);
        using var data = new DataService(db.ConnectionString, writer);
        using var assets = new AssetService(new PlayerDataRepository(db.ConnectionString, ItemConfig.Empty), data, ItemConfig.Empty);

        async Task Write(int n)
        {
            if (!asset)
            {
                if (writer.Write(new[] { DataChange.ForPosition(pid, 1, n, 0) }) != 1)
                    throw new InvalidOperationException("Position update failed");
                return;
            }
            var response = await assets.ExecuteAsync(new RpcEnvelope
            {
                OpId = RpcCodec.MakeOpId(pid, 0, "dbprofile"), Method = (int)RpcMethod.AddCoin,
                CommandId = "profile-" + n,
                Payload = RpcCodec.Serialize(new RpcAddCoinReq { Delta = 1, Reason = "db_profile" })
            });
            if (response.Code != 0 || RpcCodec.Deserialize<RpcAck>(response.Payload).Code != 0)
                throw new InvalidOperationException("Asset update failed");
        }

        for (int n = 1; n <= Warmup; ++n) await Write(n);
        var before = await ReadCounters(cmd);
        int injected = 0;
        var latencies = new double[Samples];
        var run = Stopwatch.StartNew();
        for (int i = 0; i < Samples; ++i)
        {
            int n = Warmup + i + 1;
            bool inject = blocked && i % 8 == 0;
            using var blocker = inject ? await observer.BeginTransactionAsync() : null;
            if (inject)
            {
                cmd.Transaction = blocker;
                cmd.CommandText = "SELECT id FROM player WHERE id=@pid FOR UPDATE";
                if (await cmd.ExecuteScalarAsync() == null) throw new InvalidOperationException("Missing test row");
            }
            // 两组都经同一线程池入口。持锁时监测线程不能被同步批写阻塞。
            var clock = Stopwatch.StartNew();
            var send = Task.Run(() => Write(n));
            if (inject)
            {
                cmd.CommandText = @"SELECT COUNT(*) FROM performance_schema.data_lock_waits w
JOIN performance_schema.threads t ON t.THREAD_ID=w.BLOCKING_THREAD_ID
WHERE t.PROCESSLIST_ID=CONNECTION_ID()";
                while (Convert.ToInt64(await cmd.ExecuteScalarAsync()) == 0)
                {
                    if (send.IsCompleted || clock.ElapsedMilliseconds > 3000)
                        throw new TimeoutException("Writer did not reach row lock");
                    await Task.Delay(2);
                }
                await Task.Delay(30);
                await blocker.RollbackAsync();
                cmd.Transaction = null;
                ++injected;
            }
            await send;
            latencies[i] = clock.Elapsed.TotalMilliseconds;
        }
        run.Stop();
        var after = await ReadCounters(cmd);
        long waits = after.Waits - before.Waits, waitMs = after.Milliseconds - before.Milliseconds;
        if (waits != injected || (injected > 0 && waitMs <= 0))
            throw new InvalidOperationException($"Unexpected MySQL counters: injected={injected} waits={waits} ms={waitMs}");
        cmd.CommandText = asset
            ? @"SELECT ucoin FROM player WHERE id=@pid AND assetVersion=ucoin
AND (SELECT COUNT(*) FROM asset_command WHERE playerId=@pid AND resultCode=0)=ucoin
AND (SELECT SUM(deltaCoin) FROM item_log WHERE playerId=@pid)=ucoin"
            : "SELECT posX FROM player WHERE id=@pid AND posVersion>0";
        if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) != Warmup + Samples)
            throw new InvalidOperationException("Final balance / position mismatch");
        Array.Sort(latencies);
        double P(int pct) => latencies[(Samples * pct + 99) / 100 - 1];
        var stats = asset ? PerfStats.For("mysql", "asset", RpcMethod.AddCoin) : PerfStats.For("mysql", "batch");
        Console.WriteLine($"STAGES mode={mode} warmup={Warmup} {stats.Snapshot()}");
        Console.WriteLine(FormattableString.Invariant(
            $"MYSQL mode={mode} success={Samples} injected={injected} rowWaits={waits} rowWaitMs={waitMs} p50Ms={P(50):F3} p99Ms={P(99):F3} successPerSec={Samples / run.Elapsed.TotalSeconds:F1}"));
        return 0;
    }
}
