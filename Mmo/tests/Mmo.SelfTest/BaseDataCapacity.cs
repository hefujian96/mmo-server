using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Server.Data;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.SelfTest;

// Exercise the actual Base and DataHost processes, with fresh players per stage.
// The test client stands in for upstream services. It never writes measured changes itself.
internal static class BaseDataCapacity
{
    private const int Slots = 12, StageMs = 20_000, TimeoutMs = 3000;
    private readonly record struct Sample(int Code, double Ms, double LateMs);
    private sealed class Actor(long id)
    {
        public readonly long Id = id;
        public long Epoch;
        public int Coins, Positions;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length is not (3 or 5) || Environment.GetEnvironmentVariable("MMO_SELFTEST_REDIS") != "127.0.0.1:14878")
            throw new ArgumentException("Use test-isolated.ps1 -BaseDataCapacity");
        using var db = await DatabaseProfile.OpenIsolatedAsync();
        await db.ChangeDatabaseAsync("mmo_stack");
        using var cmd = db.CreateCommand();
        using var baseHost = Process.GetProcessById(int.Parse(args[1]));
        using var dataHost = Process.GetProcessById(int.Parse(args[2]));
        if (baseHost.ProcessName != "Mmo.Server.BaseHost" || dataHost.ProcessName != "Mmo.Server.DataHost")
            throw new InvalidOperationException("Expected isolated Base and Data processes");
        using var client = RpcClient.ForEndpoint("base", "127.0.0.1", 7201);
        bool passed = true;
        int first = 88000000;
        // Exercise the first asset commit, remote writer connection and position flush before sampling.
        await RunStage(256, 0, 1, 5000, warmup: true);
        first += 256;
        if (args.Length == 5)
        {
            int rate = int.Parse(args[3]), duration = int.Parse(args[4]);
            if (rate is not (1500 or 2000 or 2250 or 2500) || duration is < 20 or > 300 || duration % 20 != 0)
                throw new ArgumentException("Invalid fixed workload");
            await RunStage(5000, 0, rate * duration / 5000, duration * 1000);
            Console.WriteLine($"BASE_DATA_END verified={passed}");
            return passed ? 0 : 1;
        }
        foreach (var count in new[] { 500, 1000, 2000, 3000, 5000 })
        {
            await RunStage(count, 0, 4);
            first += count;
        }
        // Hold population constant while increasing offered work independently of player count.
        foreach (int cycles in new[] { 6, 8, 10 })
        {
            await RunStage(5000, 0, cycles);
            first += 5000;
        }
        foreach (var workers in new[] { 8, 32, 128 })
        {
            await RunStage(512, workers, 0);
            first += 512;
        }
        Console.WriteLine($"BASE_DATA_END verified={passed}");
        return passed ? 0 : 1;

        async Task RunStage(int count, int workers, int cycles, int durationMs = StageMs, bool warmup = false)
        {
            var actors = Enumerable.Range(first, count).Select(id => new Actor(id)).ToArray();
            await SeedAsync(cmd, first, count);
            // Claim a real session and prime the asset cache. Keep setup outside the timed interval.
            var setup = new ParallelOptions { MaxDegreeOfParallelism = 32 };
            await Parallel.ForEachAsync(actors, setup, async (actor, _) =>
            {
                var r = await client.CallAsync(RpcMethod.SelectPlayer, new ReqSelectPlayer { PlayerId = actor.Id },
                    TimeoutMs, opId: RpcCodec.MakeOpId(actor.Id, actor.Id, "select"));
                var select = RpcCodec.Deserialize<ResSelectPlayer>(r.Payload);
                actor.Epoch = select.SessionEpoch;
                if (r.Code != 0 || select.Code != 0 || select.Player?.PlayerId != actor.Id || actor.Epoch <= 0 ||
                    await RequestAsync(client, actor, RpcMethod.Backpack) != 0)
                    throw new InvalidOperationException($"Could not prepare player {actor.Id}");
            });

            if (workers == 0) await Measure("mixed", count * cycles,
                new[] { RpcMethod.Backpack, RpcMethod.AddCoin, RpcMethod.SavePosition });
            else
            {
                await Measure("read", 8192, new[] { RpcMethod.Backpack });
                await Measure("write", 4096, new[] { RpcMethod.AddCoin });
            }
            await Parallel.ForEachAsync(actors, setup, async (actor, _) =>
            {
                var response = await client.CallAsync(RpcMethod.Offline, new RpcOfflineReq { PlayerId = actor.Id },
                    TimeoutMs, opId: RpcCodec.MakeOpId(actor.Id, 0, "end"), sessionEpoch: actor.Epoch);
                if (response.Code != 0 || RpcCodec.Deserialize<RpcAck>(response.Payload).Code != 0)
                    throw new InvalidOperationException($"Could not unload player {actor.Id}");
            });

            async Task Measure(string mode, int samples, RpcMethod[] methods)
            {
                var results = methods.Select(_ => new Sample[samples]).ToArray();
                var before = await DatabaseProfile.ReadCounters(cmd);
                var baseCpu = baseHost.TotalProcessorTime;
                var dataCpu = dataHost.TotalProcessorTime;
                var sw = Stopwatch.StartNew();
                async Task Send(int path, int index, Actor actor, double due = 0)
                {
                    var lag = workers == 0 ? Math.Max(0, sw.Elapsed.TotalMilliseconds - due) : 0;
                    long started = Stopwatch.GetTimestamp();
                    int code = await RequestAsync(client, actor, methods[path]);
                    results[path][index] = new Sample(code, Stopwatch.GetElapsedTime(started).TotalMilliseconds, lag);
                }

                async Task Drive(int i)
                {
                    if (workers > 0)
                    {
                        // A single worker owns each actor so expected versions stay deterministic.
                        for (int j = i; j < samples; j += workers)
                            await Send(0, j, actors[j % count]);
                        return;
                    }
                    // Stagger the actors and rotate their first action to avoid synchronized bursts.
                    // Only one outstanding RPC per player. Missed deadlines remain visible in LateMs.
                    for (int step = 0; step < cycles * methods.Length; step++)
                    {
                        double due = (step + (double)i / count) * durationMs / (methods.Length * cycles);
                        double delay = due - sw.Elapsed.TotalMilliseconds;
                        if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay));
                        await Send((step + i) % methods.Length, (step / methods.Length) * count + i, actors[i], due);
                    }
                }
                await Task.WhenAll(Enumerable.Range(0, workers == 0 ? count : workers).Select(Drive));
                sw.Stop();
                double seconds = sw.Elapsed.TotalSeconds;
                double baseCores = (baseHost.TotalProcessorTime - baseCpu).TotalSeconds / seconds;
                double dataCores = (dataHost.TotalProcessorTime - dataCpu).TotalSeconds / seconds;
                var after = await DatabaseProfile.ReadCounters(cmd);
                int coins = mode == "mixed" ? cycles : mode == "write" ? samples / count : 0;
                int positions = mode == "mixed" ? cycles : 0;
                var check = await VerifyAsync(cmd, first, count, coins, positions);
                bool verified = check.Correct == count && results.All(path => path.All(s => s.Code == 0));
                if (warmup)
                {
                    if (!verified) throw new InvalidOperationException("Base/Data warmup failed");
                    return;
                }
                bool onTarget = args.Length != 5 || (results.All(path => path.Count(s => s.Code == 0)
                    / seconds >= samples * 1000.0 / durationMs * 0.99));
                passed &= verified && onTarget;
                for (int k = 0; k < methods.Length; k++)
                {
                    var path = results[k];
                    var times = path.Where(s => s.Code == 0).Select(s => s.Ms).Order().ToArray();
                    var row = new
                    {
                        mode, players = count, workers, method = methods[k].ToString(), onTarget,
                        rankEnabled = Mmo.Shared.Redis.RankWriter.Enabled,
                        lanes = PositionBatch.Lanes, poolMode = Environment.GetEnvironmentVariable("MMO_DATA_POOL_MODE") ?? "shared",
                        fused = Environment.GetEnvironmentVariable("MMO_COIN_FUSED") != "0",
                        targetPerSec = workers == 0 ? samples * 1000 / durationMs : 0, seconds = Math.Round(seconds, 3),
                        sent = samples, success = times.Length,
                        perSec = Math.Round(times.Length / seconds, 1),
                        p50Ms = Percentile(times, 50), p95Ms = Percentile(times, 95), p99Ms = Percentile(times, 99),
                        startLateP99Ms = Percentile(path.Select(s => s.LateMs).Order().ToArray(), 99),
                        rejected = path.Count(s => s.Code == 503), timeout = path.Count(s => s.Code == 504),
                        other = path.Count(s => s.Code is not (0 or 503 or 504)),
                        baseCores = Math.Round(baseCores, 3), dataCores = Math.Round(dataCores, 3),
                        rowWaits = after.Waits - before.Waits, rowWaitMs = after.Milliseconds - before.Milliseconds,
                        positionDrainMs = check.Drain, correctPlayers = check.Correct, verified
                    };
                    Console.WriteLine("BASE_DATA " + JsonSerializer.Serialize(row));
                }
            }
        }
    }

    private static double? Percentile(double[] sorted, int pct)
        => sorted.Length == 0 ? null : Math.Round(sorted[(sorted.Length * pct + 99) / 100 - 1], 3);

    private static async Task<int> RequestAsync(RpcClient client, Actor a, RpcMethod method)
    {
        string command = null;
        IMessage body;
        switch (method)
        {
            case RpcMethod.Backpack:
                body = new ReqPullBackpack();
                break;
            case RpcMethod.SavePosition:
                body = new RpcSavePosReq { MapId = 1, X = ++a.Positions, Z = a.Id % 100, Sequence = a.Positions };
                break;
            case RpcMethod.AddCoin:
                command = $"bd-{a.Id}-{++a.Coins}";
                body = new RpcAddCoinReq { Delta = 1, Reason = "capacity" };
                break;
            default: throw new ArgumentOutOfRangeException(nameof(method));
        }
        // SavePosition is an internal call with an epoch checked by Base itself.
        long account = method == RpcMethod.SavePosition ? 0 : a.Id;
        var response = await client.CallAsync(method, body, TimeoutMs, sessionEpoch: a.Epoch,
            opId: RpcCodec.MakeOpId(a.Id, account, command ?? method.ToString()), commandId: command);
        if (response.Code != 0) return response.Code;
        if (method == RpcMethod.SavePosition)
        {
            var accepted = RpcCodec.Deserialize<RpcPositionResult>(response.Payload);
            return accepted.Status == PositionStatus.Accepted && accepted.Epoch == a.Epoch &&
                accepted.Sequence == a.Positions ? 0 : -1;
        }
        if (method != RpcMethod.Backpack) return RpcCodec.Deserialize<RpcAck>(response.Payload).Code;
        var bag = RpcCodec.Deserialize<ResBackpack>(response.Payload);
        if (bag.Code != 0) return bag.Code;
        return bag.Coin == a.Coins && bag.Items?.Length == Slots ? 0 : -1;
    }

    private static async Task SeedAsync(MySqlCommand cmd, int first, int count)
    {
        cmd.CommandText = @"INSERT INTO player
(id,accountId,name,job,level,exp,hp,maxHp,mp,maxMp,ucoin,mapId,posX,posZ,updatedAt) VALUES " +
            string.Join(",", Enumerable.Range(first, count)
                .Select(id => $"({id},{id},'bd{id}',1,1,0,100,100,100,100,0,1,0,0,UNIX_TIMESTAMP())"));
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = $@"INSERT INTO item_instance (id,ownerId,tid,num,updatedAt)
SELECT p.id*100+s.n,p.id,5009,1,UNIX_TIMESTAMP() FROM player p CROSS JOIN
({string.Join(" UNION ALL ", Enumerable.Range(1, Slots).Select(i => $"SELECT {i} AS n"))}) s
WHERE p.id BETWEEN {first} AND {first + count - 1}";
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<(int Correct, long Drain)> VerifyAsync(MySqlCommand cmd, int first, int count,
        int coins, int positions)
    {
        int last = first + count - 1;
        long drain = 0;
        if (positions > 0)
        {
            // An RPC ack only means that Base accepted the position for asynchronous flushing.
            var clock = Stopwatch.StartNew();
            cmd.CommandText = $@"SELECT COUNT(*) FROM player WHERE id BETWEEN {first} AND {last}
                AND posX={positions} AND posZ=MOD(id,100) AND posVersion>0 AND posSeq={positions}";
            while (Convert.ToInt32(await cmd.ExecuteScalarAsync()) < count && clock.ElapsedMilliseconds < 15000)
                await Task.Delay(25);
            drain = clock.ElapsedMilliseconds;
        }
        cmd.CommandText = $@"SELECT COUNT(*) FROM player p
WHERE p.id BETWEEN {first} AND {last} AND p.ucoin={coins} AND p.assetVersion={coins}
AND p.mapId=1 AND p.posX={positions} AND p.posZ=IF({positions}=0,0,MOD(p.id,100))
AND p.posSeq={positions} AND IF({positions}=0,p.posVersion=0,p.posVersion>0)
AND (SELECT COUNT(*) FROM item_instance i WHERE i.ownerId=p.id)={Slots}
AND (SELECT COUNT(*) FROM asset_command a WHERE a.playerId=p.id)={coins}
AND (SELECT COUNT(*) FROM item_log l WHERE l.playerId=p.id)={coins}
AND (SELECT COUNT(*) FROM item_log l JOIN asset_command a
     ON a.playerId=l.playerId AND a.commandId=l.commandId
     WHERE l.playerId=p.id AND l.deltaCoin=1 AND a.resultCode=0
       AND a.assetVersion BETWEEN 1 AND {coins}
       AND a.commandId=CONCAT('bd-',p.id,'-',a.assetVersion))={coins}";
        return (Convert.ToInt32(await cmd.ExecuteScalarAsync()), drain);
    }
}
