using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Threading;

namespace Mmo.Shared.Rpc;

/// <summary>只按进程内服务名与方法记账，不使用来自网络的服务名、玩家号或命令号。</summary>
public static class PerfStats
{
    private static readonly ConcurrentDictionary<(string Side, string Service, RpcMethod Method), Series> All = new();
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("MMO_PERF") == "1";
    private static readonly Timer Reporter = Enabled ? new Timer(Report, null, 10000, 10000) : null;
    private static int _logging;

    public static Series For(string side, string service, RpcMethod method = default)
    {
        if (!Enabled) return null;
        var key = (side, service, method);
        if (All.TryGetValue(key, out var series)) return series;
        lock (All)
        {
            if (All.Count >= 512 || (method != default && !Enum.IsDefined(method))) return null;
            return All.GetOrAdd(key, static _ => new Series());
        }
    }

    private static void Report(object state)
    {
        if (Interlocked.Exchange(ref _logging, 1) != 0) return;
        try
        {
            foreach (var (key, series) in All)
                RpcLog.Info($"[perf] {key.Side}/{key.Service}/{key.Method} {series.Snapshot()}");
        }
        catch (Exception) { /* 诊断输出失败不能终止进程 */ }
        finally { Volatile.Write(ref _logging, 0); }
    }

    public enum Stage { Connect, Send, Wait, Queue, Handle, Reply, Open, Begin, Receipt, Version, Apply, Commit, Rollback, ReplyGate, ReplyEncode, ReplyWrite }

    public sealed class Series
    {
        private readonly long[][] _bins = new long[(int)Stage.ReplyWrite + 1][];
        private long _total, _timeout, _rejected, _failed;

        public void Finish(int code)
        {
            Interlocked.Increment(ref _total);
            if (code == 504) Interlocked.Increment(ref _timeout);
            else if (code == 503) Interlocked.Increment(ref _rejected);
            else if (code != 0) Interlocked.Increment(ref _failed);
        }

        public Scope Measure(Stage stage) => new(this, stage);

        public void Observe(Stage stage, long start, long end)
        {
            ref var slot = ref _bins[(int)stage];
            var bins = Volatile.Read(ref slot);
            if (bins == null)
            {
                bins = new long[33];
                bins = Interlocked.CompareExchange(ref slot, bins, null) ?? bins;
            }
            // 微秒向上取整到 2 的幂，分位数返回桶上界。
            long us = (long)Math.Ceiling((end - start) * 1_000_000.0 / Stopwatch.Frequency);
            int bin = us <= 1 ? 0 : Math.Min(32, BitOperations.Log2((ulong)(us - 1)) + 1);
            Interlocked.Increment(ref bins[bin]);
        }

        // A detached copy lets a measurement window exclude warmup without resetting live counters.
        public long[] Histogram(Stage stage)
        {
            var copy = new long[33];
            var bins = Volatile.Read(ref _bins[(int)stage]);
            if (bins != null)
                for (int i = 0; i < copy.Length; ++i) copy[i] = Interlocked.Read(ref bins[i]);
            return copy;
        }

        public string Snapshot()
        {
            long count = Interlocked.Read(ref _total);
            long timeout = Interlocked.Read(ref _timeout), rejected = Interlocked.Read(ref _rejected);
            var result = new StringBuilder($"n={count} timeout={timeout} reject={rejected} failed={Interlocked.Read(ref _failed)} ");
            result.Append($"timeoutPct={100.0 * timeout / Math.Max(1, count):F2} rejectPct={100.0 * rejected / Math.Max(1, count):F2} us(p50/p95/p99)");
            Span<long> snapshot = stackalloc long[33];
            for (int i = 0; i < _bins.Length; i++)
            {
                var bins = Volatile.Read(ref _bins[i]);
                if (bins == null) continue;
                long n = 0;
                for (int j = 0; j < bins.Length; j++) snapshot[j] = n += Interlocked.Read(ref bins[j]);
                if (n > 0) result.Append($" {(Stage)i}[{n}]={Bound(snapshot,n,50)}/{Bound(snapshot,n,95)}/{Bound(snapshot,n,99)}");
            }
            return result.ToString();
        }

        private static long Bound(ReadOnlySpan<long> cumulative, long count, int pct)
        {
            for (int i = 0; i < cumulative.Length; i++)
                if (cumulative[i] * 100 >= count * pct) return 1L << i;
            return 0;
        }
    }

    public readonly struct Scope : IDisposable
    {
        private readonly Series _series;
        private readonly Stage _stage;
        private readonly long _start;

        public Scope(Series series, Stage stage)
        {
            _series = series;
            _stage = stage;
            _start = Stopwatch.GetTimestamp();
        }

        public void Dispose() => _series?.Observe(_stage, _start, Stopwatch.GetTimestamp());
    }
}
