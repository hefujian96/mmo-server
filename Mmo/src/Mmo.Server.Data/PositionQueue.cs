using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Data;

public sealed partial class DataService
{
    private sealed class PendingPosition(PositionRow row)
    {
        public readonly PositionRow Row = row;
        public readonly long Started = System.Diagnostics.Stopwatch.GetTimestamp();
        public readonly long Since = Environment.TickCount64;
        public readonly TaskCompletionSource<PositionStatus> Completion = row.Sequence == RpcSavePosReq.Final
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
    }

    private readonly Dictionary<long, PendingPosition> _positions = new();
    private sealed class PositionLane
    {
        public readonly Queue<long> Ready = new();
        public volatile bool Failed;
        public readonly SemaphoreSlim Wake = new(0, 1);
        public void Signal()
        {
            if (Wake.CurrentCount == 0) Wake.Release();
        }
    }
    private readonly PositionLane[] _lanes = Array.ConvertAll(new int[PositionBatch.Lanes], _ => new PositionLane());
    private Task _positionWorker;
    private long _positionErrors, _positionCommits, _positionConflicts, _positionRetries;
    private static readonly int PositionBatchSize = PositionBatch.Setting("MMO_POSITION_BATCH", 128, 64, 128, 256);
    private static readonly int PositionWindow = PositionBatch.Setting("MMO_POSITION_WINDOW_MS", 100, 50, 100, 200);

    public Task<bool> FenceAsync(long pid, long epoch) => ((IPositionWriter)_writer).FenceAsync(pid, epoch);

    public async Task<PositionStatus> SavePositionAsync(PositionRow row)
    {
        if (row == null || !row.Valid || _writer is not IPositionWriter) return PositionStatus.Rejected;
        var lane = _lanes[PositionBatch.Lane(row.PlayerId)];
        PendingPosition entry;
        lock (_lock)
        {
            if (!_running) return PositionStatus.Rejected;
            bool replace = _positions.TryGetValue(row.PlayerId, out var old);
            if (replace && (row.Epoch < old.Row.Epoch ||
                (row.Epoch == old.Row.Epoch && row.Sequence < old.Row.Sequence))) return PositionStatus.Superseded;
            if (replace && row.Epoch == old.Row.Epoch && row.Sequence == old.Row.Sequence)
            {
                if (row != old.Row) return PositionStatus.Conflict;
                entry = old;
            }
            else
            {
                int limit = row.Sequence == RpcSavePosReq.Final ? HighWatermark : HighWatermark - 256;
                if (!replace && _pending.Count + _positions.Count >= limit)
                {
                    Interlocked.Increment(ref _busy);
                    return PositionStatus.Rejected;
                }
                if (!replace) lane.Ready.Enqueue(row.PlayerId);
                else
                {
                    old.Completion?.TrySetResult(PositionStatus.Superseded);
                    Interlocked.Increment(ref _merged);
                }
                _positions[row.PlayerId] = entry = new PendingPosition(row);
                Interlocked.Increment(ref _enqueued);
            }
            if (entry.Completion != null || lane.Ready.Count >= PositionBatchSize) lane.Signal();
        }
        if (entry.Completion == null) return PositionStatus.Accepted;
        try { return await entry.Completion.Task.WaitAsync(TimeSpan.FromMilliseconds(1500)); }
        catch (TimeoutException) { return PositionStatus.Unknown; }
    }

    private async Task FlushPositionsAsync(PositionLane lane)
    {
        var writer = (IPositionWriter)_writer;
        int failures = 0;
        while (true)
        {
            if (_running) await lane.Wake.WaitAsync(PositionWindow);
            PendingPosition[] entries;
            lock (_lock)
            {
                if (!_running && lane.Ready.Count == 0) return;
                // 连续失败时缩小批次，失败快照移到队尾，避免单行异常卡住整个分区。
                int size = Math.Min(lane.Ready.Count, Math.Max(1, PositionBatchSize >> Math.Min(failures, 8)));
                if (size == 0) continue;
                entries = new PendingPosition[size];
                for (int i = 0; i < size; i++) entries[i] = _positions[lane.Ready.Dequeue()];
                if (lane.Ready.Count > 0) lane.Signal();
            }

            Array.Sort(entries, static (a,b) => a.Row.PlayerId.CompareTo(b.Row.PlayerId));
            PositionStatus[] states = null;
            try
            {
                var results = await writer.SaveAsync(Array.ConvertAll(entries, e => e.Row));
                if (results?.Length != entries.Length ||
                    Array.Exists(results, s => s is not (PositionStatus.Committed or PositionStatus.Superseded
                        or PositionStatus.Conflict or PositionStatus.Missing)))
                    throw new InvalidOperationException("Invalid position response");
                states = results;
                failures = 0;
            }
            catch (Exception ex)
            {
                Interlocked.Add(ref _positionErrors, entries.Length);
                if (++failures == 1 || failures % 10 == 0)
                    Console.Error.WriteLine($"[positions] failures={failures} count={entries.Length} {ex.Message}");
            }

            lane.Failed = states == null;
            lock (_lock)
            {
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    long pid = entry.Row.PlayerId;
                    // 在途期间到达的新快照复用队列槽位，旧回执不能清除它。
                    if (states == null || !ReferenceEquals(_positions[pid], entry))
                    {
                        lane.Ready.Enqueue(pid);
                        lane.Signal();
                        continue;
                    }
                    _positions.Remove(pid);
                    if (states[i] == PositionStatus.Committed)
                    {
                        Interlocked.Increment(ref _positionCommits);
                        var perf = PerfStats.For("base", "positions");
                        perf?.Observe(PerfStats.Stage.Queue, entry.Started, System.Diagnostics.Stopwatch.GetTimestamp());
                        perf?.Finish(0);
                    }
                    if (states[i] is PositionStatus.Missing or PositionStatus.Conflict)
                    {
                        Interlocked.Increment(ref _positionConflicts);
                        Console.Error.WriteLine($"[positions] pid={pid} epoch={entry.Row.Epoch} seq={entry.Row.Sequence} {states[i]}");
                    }
                    entry.Completion?.TrySetResult(states[i]);
                }
            }
            if (states != null) continue;
            if (!_running) return;
            Interlocked.Increment(ref _positionRetries);
            await Task.Delay(Math.Min(1000, 50 << Math.Min(failures, 5)) + Random.Shared.Next(30));
        }
    }

    private string PositionStats()
    {
        lock (_lock)
        {
            long oldest = Environment.TickCount64;
            foreach (var entry in _positions.Values) oldest = Math.Min(oldest, entry.Since);
            return $"lanes={_lanes.Length} positions={_positions.Count} committed={_positionCommits} oldestMs={Environment.TickCount64-oldest} " +
                $"errors={_positionErrors} retries={_positionRetries} conflicts={_positionConflicts}";
        }
    }
}
