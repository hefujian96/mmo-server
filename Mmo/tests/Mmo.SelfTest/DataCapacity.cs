using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Mmo.Game.Items;
using Mmo.Server.Data;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.SelfTest;

// Fixed population across concurrency levels. Each worker waits for its previous RPC.
// An asset stream always stays on one worker. Mixed pairs share the same player row.
internal static class DataCapacity
{
    private const int Groups = 32, Warmup = 64;
    private static readonly byte[] CoinHash = SHA256.HashData(
        RpcCodec.Serialize(new RpcAddCoinReq { Delta = 1, Reason = "capacity" }));

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 2 && args[1] == "worker") return await DataCapacityWorker.RunAsync();
        if (args.Length != 5 || args[1] is not ("batch" or "asset" or "mixed")
            || !int.TryParse(args[2], out int workers) || workers < 1 || Groups % workers != 0
            || !int.TryParse(args[3], out int samples) || samples is < 64 or > 65536 || samples % 64 != 0
            || !int.TryParse(args[4], out int width) || width is < 1 or > 32)
            throw new ArgumentException("Expected mode, workers (1/2/4/8/16/32), samples (multiple of 64), batch size (1..32)");
        string mode = args[1];
        using var observer = await DatabaseProfile.OpenIsolatedAsync();
        using var cmd = observer.CreateCommand();
        // Disjoint test ranges. No deletes, and a repeated run on a non-fresh instance fails on insert.
        int scenario = mode == "batch" ? 0 : mode == "asset" ? 1 : 2;
        int first = 93000000 + (scenario * 100 + workers) * 4096;
        int players = Groups * width;
        cmd.CommandText = @"INSERT INTO player
(id,accountId,name,job,level,exp,hp,maxHp,mp,maxMp,ucoin,mapId,posX,posZ,updatedAt) VALUES " +
            string.Join(",", Enumerable.Range(first, players * 2)
                .Select(id => $"({id},{id},'cap{id}',1,1,0,100,100,100,100,0,1,0,0,UNIX_TIMESTAMP())"));
        await cmd.ExecuteNonQueryAsync();

        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true, ArgumentList = { typeof(DataCapacity).Assembly.Location, "--data-capacity", "worker" }
        };
        using var server = Process.Start(info) ?? throw new InvalidOperationException("Cannot start Data worker");
        async Task<string> Read(string prefix, int seconds = 30)
        {
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            while (await server.StandardOutput.ReadLineAsync(timeout.Token) is string line)
            {
                if (line.StartsWith(prefix, StringComparison.Ordinal)) return line.Substring(prefix.Length);
                Console.WriteLine(line);
            }
            throw new InvalidOperationException($"Missing Data worker response: {prefix}");
        }
        try
        {
            int port = int.Parse(await Read("READY "));
            using var client = RpcClient.ForEndpoint(DataCapacityWorker.Service, "127.0.0.1", port);
            var warm = await DriveAsync(client, mode, first, workers, Warmup, width);
            if (warm.Any(s => s.Code != 0)) throw new InvalidOperationException("Warmup failed");
            var before = await DatabaseProfile.ReadCounters(cmd);
            server.StandardInput.WriteLine("BEGIN");
            await Read("MEASURING");
            // Drain diagnostic output during the load so a full stdout pipe cannot stall the server.
            var final = Read("SERVER ", 120 + samples / 10);
            var watch = Stopwatch.StartNew();
            var results = await DriveAsync(client, mode, first + players, workers, samples, width);
            watch.Stop();
            server.StandardInput.WriteLine("END");
            using var report = JsonDocument.Parse(await final);
            await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (server.ExitCode != 0) throw new InvalidOperationException("Data worker failed");
            var after = await DatabaseProfile.ReadCounters(cmd);
            int batches = results.Count(s => !s.Asset);
            int coins = samples - batches;
            bool verified = await VerifyAsync(cmd, first + players, players, batches / Groups, coins / Groups);
            bool complete = results.All(s => s.Code == 0);
            var stats = report.RootElement;
            foreach (var (key, count) in new[] { ("batch", batches), ("asset", coins) })
                foreach (var stage in new[] { "Queue", "Commit" })
                    complete &= stats.GetProperty(key).GetProperty(stage).GetProperty("count").GetInt64() == count;

            var seconds = watch.Elapsed.TotalSeconds;
            object Summary(bool asset)
            {
                var path = results.Where(s => s.Asset == asset).ToArray();
                var times = path.Where(s => s.Code == 0).Select(s => s.Ms).Order().ToArray();
                double? P(int pct) => times.Length == 0 ? null : times[(times.Length * pct + 99) / 100 - 1];
                return new
                {
                    sent = path.Length, success = times.Length, successPerSec = times.Length / seconds,
                    rowsPerSec = times.Length * (asset ? 1 : width) / seconds,
                    rejected = path.Count(s => s.Code == 503), timeout = path.Count(s => s.Code == 504),
                    failed = path.Count(s => s.Code is not (0 or 503 or 504)),
                    p50Ms = P(50), p95Ms = P(95), p99Ms = P(99)
                };
            }
            var result = new
            {
                mode, workers, samples, width, players, warmup = Warmup, seconds, processorCount = Environment.ProcessorCount,
                mysql = observer.ServerVersion, poolSize = 8, runtime = Environment.Version.ToString(),
                rowWaits = after.Waits - before.Waits, rowWaitMs = after.Milliseconds - before.Milliseconds,
                batch = Summary(false), asset = Summary(true), server = stats, verified, complete
            };
            Console.WriteLine("CAPACITY " + JsonSerializer.Serialize(result));
            return verified && complete ? 0 : 1;
        }
        finally
        {
            if (!server.HasExited) { server.Kill(true); server.WaitForExit(); }
        }
    }

    private readonly record struct Sample(bool Asset, int Code, double Ms);

    private static async Task<Sample[]> DriveAsync(RpcClient client, string mode, int first, int workers, int count, int width)
    {
        var results = new Sample[count];
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Run(int worker)
        {
            await start.Task;
            for (int i = worker; i < count; i += workers)
            {
                // Swap roles between pairs of requests. Faster workers cannot finish the
                // entire asset stream early, leaving a long batch-only tail.
                bool coinTurn = (i / workers + worker) % 2 == 1;
                bool asset = mode == "asset" || (mode == "mixed" && coinTurn);
                int sequence = mode == "mixed" ? i / 2 : i;
                long pid = first + sequence % Groups;
                int version = 1 + sequence / Groups;
                long begin = Stopwatch.GetTimestamp();
                int code = asset ? await CoinAsync(client, pid, version) : await BatchAsync(client, pid, version, width);
                results[i] = new Sample(asset, code, Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
            }
        }
        var tasks = Enumerable.Range(0, workers).Select(Run).ToArray();
        start.SetResult();
        await Task.WhenAll(tasks);
        return results;
    }

    private static async Task<int> BatchAsync(RpcClient client, long first, int version, int width)
    {
        var changes = new DataChangeWire[width];
        for (int i = 0; i < width; i++)
        {
            var change = DataChange.ForPosition(first + Groups * i, 1, version, 0);
            change.Version = version;
            changes[i] = DataWireConvert.ToWire(change);
        }
        // Match RemoteDataWriter.Write, including the shared lane for batches without a player key.
        var response = await client.CallAsync(RpcMethod.DataWriteBatch, new DataBatchWire { Changes = changes },
            10000, idempotent: false, opId: "");
        return response.Code;
    }

    private static async Task<int> CoinAsync(RpcClient client, long pid, int version)
    {
        string id = $"cap-{pid}-{version}";
        var player = new PlayerData { PlayerId = pid, AccountId = pid, Name = "cap" + pid, Coin = version,
            Hp = 100, Mp = 100, MaxMp = 100 };
        var batch = new AssetBatchWire
        {
            Receipt = new AssetReceipt
            {
                PlayerId = pid, CommandId = id, Method = (int)RpcMethod.AddCoin, Version = version,
                RequestHash = CoinHash, Result = RpcCodec.Serialize(new RpcAck())
            },
            Changes = new[]
            {
                DataWireConvert.ToWire(DataChange.ForPlayer(player, version - 1)),
                DataWireConvert.ToWire(DataChange.ForLog(AssetLogEntry.Coin(id, pid, 1, "capacity")))
            }
        };
        var response = await client.CallAsync(RpcMethod.DataAssetCommand, batch, 10000,
            idempotent: false, opId: RpcCodec.MakeOpId(pid, 0, id), commandId: id);
        if (response.Code != 0) return response.Code;
        var r = RpcCodec.Deserialize<AssetReceipt>(response.Payload);
        return !r.Replay && r.Code == 0 && r.PlayerId == pid && r.Version == version && r.CommandId == id
            && r.Method == batch.Receipt.Method && r.RequestHash.AsSpan().SequenceEqual(CoinHash) ? 0 : 500;
    }

    private static async Task<bool> VerifyAsync(MySqlCommand cmd, int first, int players, int moves, int coins)
    {
        cmd.Parameters.AddWithValue("@first", first);
        cmd.Parameters.AddWithValue("@last", first + players - 1);
        cmd.Parameters.AddWithValue("@coinEnd", first + Groups);
        cmd.Parameters.AddWithValue("@moves", moves);
        cmd.Parameters.AddWithValue("@coins", coins);
        cmd.CommandText = @"SELECT COUNT(*) FROM player p
WHERE p.id BETWEEN @first AND @last AND p.posX=@moves AND p.posVersion=@moves
AND p.ucoin=IF(p.id<@coinEnd,@coins,0) AND p.assetVersion=p.ucoin
AND (SELECT COUNT(*) FROM asset_command a WHERE a.playerId=p.id)=p.ucoin
AND (SELECT COUNT(*) FROM item_log l WHERE l.playerId=p.id)=p.ucoin
AND (SELECT COUNT(*) FROM item_log l JOIN asset_command a
     ON a.playerId=l.playerId AND a.commandId=l.commandId
     WHERE l.playerId=p.id AND l.deltaCoin=1 AND a.resultCode=0
       AND a.commandId=CONCAT('cap-',p.id,'-',a.assetVersion))=p.ucoin";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) == players;
    }
}
