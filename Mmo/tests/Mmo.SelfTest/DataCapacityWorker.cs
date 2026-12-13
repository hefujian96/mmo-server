using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Mmo.Shared.Rpc;
using MySqlConnector;
using Stage = Mmo.Shared.Rpc.PerfStats.Stage;

namespace Mmo.SelfTest;

// One short-lived server per case. The driver and the observer never contribute to server CPU/GC.
internal static class DataCapacityWorker
{
    internal const string Service = "data-capacity";

    internal static async Task<int> RunAsync()
    {
        if (!Console.IsInputRedirected || Environment.GetEnvironmentVariable("MMO_SELFTEST_REDIS") != "127.0.0.1:14878")
            throw new InvalidOperationException("Expected isolated worker with a control pipe");
        using var observer = await DatabaseProfile.OpenIsolatedAsync();
        var db = new MySqlConnectionStringBuilder(observer.ConnectionString) { MaximumPoolSize = 8 };
        Environment.SetEnvironmentVariable("MMO_REDIS", "127.0.0.1:14878");
        Environment.SetEnvironmentVariable("MMO_ADVERTISE_HOST", "127.0.0.1");
        using var server = new RpcServer(Service, 0);
        Mmo.Server.DataHost.Program.RegisterHandlers(server, db.ConnectionString);
        server.Start(IPAddress.Loopback);
        Console.WriteLine($"READY {server.Port}");

        if (Console.ReadLine() != "BEGIN") return 1;
        var batch = new Stages(RpcMethod.DataWriteBatch, PerfStats.For("mysql", "batch"));
        var asset = new Stages(RpcMethod.DataAssetCommand, PerfStats.For("mysql", "asset", RpcMethod.AddCoin));
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var collections = Enumerable.Range(0, 3).Select(GC.CollectionCount).ToArray();
        long allocated = GC.GetTotalAllocatedBytes();
        var watch = Stopwatch.StartNew();
        Console.WriteLine("MEASURING");
        if (Console.ReadLine() != "END") return 1;
        watch.Stop();
        process.Refresh();
        var report = new
        {
            cpuCores = (process.TotalProcessorTime - cpu).TotalSeconds / watch.Elapsed.TotalSeconds,
            allocatedBytes = GC.GetTotalAllocatedBytes() - allocated,
            gc = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - collections[i]).ToArray(),
            batch = batch.Report(), asset = asset.Report()
        };
        Console.WriteLine("SERVER " + JsonSerializer.Serialize(report));
        return 0;
    }

    private sealed class Stages
    {
        private readonly (PerfStats.Series Series, Stage Stage, long[] Start)[] _stages;

        public Stages(RpcMethod method, PerfStats.Series sql)
        {
            var rpc = PerfStats.For("server", Service, method);
            _stages = new[] { (rpc, Stage.Queue), (rpc, Stage.Handle), (sql, Stage.Open),
                (sql, Stage.Version), (sql, Stage.Apply), (sql, Stage.Commit) }
                .Select(x => (x.Item1, x.Item2, x.Item1.Histogram(x.Item2))).ToArray();
        }

        public object Report() => _stages.ToDictionary(x => x.Stage.ToString(), x =>
        {
            var bins = x.Series.Histogram(x.Stage);
            for (int i = 0; i < bins.Length; i++) bins[i] -= x.Start[i];
            long count = bins.Sum(), total = 0;
            long? p99Us = null;
            for (int i = 0; count > 0 && i < bins.Length; i++)
            {
                total += bins[i];
                if (total * 100 >= count * 99) { p99Us = 1L << i; break; }
            }
            return new { count, p99Us };
        });
    }
}
