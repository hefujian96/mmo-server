using System;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Server.DataHost;

/// <summary>在 Open 前排队。所有写入口共用总预算，分池时也不能额外创建一份总预算。</summary>
internal sealed class WriteBudget
{
    public readonly string CriticalConnection, PositionConnection;
    public readonly Gate Critical, Positions;
    public readonly string Mode;
    public string Stats => $"mode={Mode} critical[{Critical.Stats}] position[{Positions.Stats}]";

    public static WriteBudget FromEnvironment(string cs)
    {
        string raw = Environment.GetEnvironmentVariable("MMO_DATA_POSITION_SLOTS") ?? "1";
        if (!int.TryParse(raw, out int slots)) throw new ArgumentException("MMO_DATA_POSITION_SLOTS");
        return new WriteBudget(cs, Environment.GetEnvironmentVariable("MMO_DATA_POOL_MODE") ?? "shared", slots);
    }

    internal WriteBudget(string cs, string mode, int slots)
    {
        Mode = mode;
        var db = new MySqlConnectionStringBuilder(cs);
        int total = checked((int)db.MaximumPoolSize);
        if (total < 1 || mode is not ("shared" or "quota" or "split"))
            throw new ArgumentException("Expected a positive MaximumPoolSize and shared, quota or split");
        CriticalConnection = PositionConnection = cs;
        if (mode == "shared")
        {
            var shared = new SemaphoreSlim(total, total);
            Critical = new Gate(shared, "critical");
            Positions = new Gate(shared, "positions");
            return;
        }
        if (slots <= 0 || slots >= total) throw new ArgumentOutOfRangeException(nameof(slots));
        Critical = new Gate(new SemaphoreSlim(total - slots, total - slots), "critical");
        Positions = new Gate(new SemaphoreSlim(slots, slots), "positions");
        if (mode == "split")
        {
            if (!db.Pooling) throw new ArgumentException("Split requires pooling");
            // 显式区分相同大小的池。最小连接数仍受各自上限及原始总额约束。
            var other = new MySqlConnectionStringBuilder(cs);
            uint min = db.MinimumPoolSize;
            db.MinimumPoolSize = Math.Min(min, (uint)(total - slots));
            other.MinimumPoolSize = min - db.MinimumPoolSize;
            db.MaximumPoolSize = (uint)(total - slots);
            other.MaximumPoolSize = (uint)slots;
            other["Application Name"] = "Mmo.Data.Positions";
            db["Application Name"] = "Mmo.Data.Critical";
            CriticalConnection = db.ConnectionString;
            PositionConnection = other.ConnectionString;
        }
    }

    internal sealed class Gate(SemaphoreSlim slots, string name)
    {
        private const int MaxWaiting = 2048;
        private readonly PerfStats.Series _perf = PerfStats.For("db-admission", name);
        private int _active, _waiting;
        private long _rejected;
        public string Stats => $"active={_active} waiting={_waiting} rejected={_rejected}";

        public async Task<Permit> EnterAsync(int budgetMs)
        {
            bool acquired = false;
            int waiting = Interlocked.Increment(ref _waiting);
            try
            {
                int timeout = budgetMs > 0 ? Math.Min(1500, budgetMs - 1) : 1500;
                using (_perf?.Measure(PerfStats.Stage.Queue))
                    acquired = waiting <= MaxWaiting && timeout > 0 && await slots.WaitAsync(timeout);
            }
            finally { Interlocked.Decrement(ref _waiting); }
            if (!acquired)
            {
                Interlocked.Increment(ref _rejected);
                _perf?.Finish(503);
                return null;
            }
            Interlocked.Increment(ref _active);
            return new Permit(this);
        }

        private void Release(long start)
        {
            slots.Release();
            Interlocked.Decrement(ref _active);
            _perf?.Observe(PerfStats.Stage.Handle, start, System.Diagnostics.Stopwatch.GetTimestamp());
            _perf?.Finish(0);
        }

        internal sealed class Permit(Gate gate) : IDisposable
        {
            private Gate _owner = gate;
            private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();
            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_start);
        }
    }
}
