using System;
using System.Collections.Generic;
using System.Threading;
using Mmo.Shared.Rpc;
using Mmo.Shared.Messages;
using ProtoBuf;
using Mmo.Game.Items;

namespace Mmo.Server.Data;

/// <summary>数据变更的类型。</summary>
public enum DataChangeKind : byte
{
    UpsertPlayer = 1,
    UpsertItem = 2,
    DeleteItem = 3,
    AppendLog = 4,

    /// <summary>只更新位置（player.mapId/posX/posZ）。</summary>
    UpdatePosition = 5,

    /// <summary>只更新等级/经验（player.level/exp）。</summary>
    UpdateProgress = 6,

    /// <summary>整份装备位（player_equip 全量替换）。</summary>
    UpsertEquip = 7,
    TradeSettlement = 8,
}

/// <summary>一条待落库的变更。</summary>
public sealed class DataChange
{
    public DataChangeKind Kind;
    public long Key;
    public PlayerData Player;
    public long? ExpectedCoin;
    public long OwnerId;
    public ItemInstance Item;
    public AssetLogEntry Log;
    public RpcTradeSettlement Settlement;

    /// <summary>单调版本（进度/位置用）：写库时 WHERE colversion < @v，旧快照不会覆盖新数据。</summary>
    public long Version;

    // 轻量变更（位置/经验/装备）只带必要字段，不传整份 PlayerData
    public int MapId;
    public float X;
    public float Z;
    public int Level;
    public long Exp;
    public EquipSlot[] EquipSlots;
    public long[] EquipInstanceIds;

    public static DataChange ForPlayer(PlayerData p, long? expectedCoin = null) => new()
    {
        Kind = DataChangeKind.UpsertPlayer,
        Key = p.PlayerId,
        Player = p,
        ExpectedCoin = expectedCoin,
    };

    public static DataChange ForItem(long ownerId, ItemInstance item) => new()
    {
        Kind = DataChangeKind.UpsertItem,
        Key = item.Id,
        OwnerId = ownerId,
        Item = item,
    };

    public static DataChange ForItemDelete(long instanceId) => new()
    {
        Kind = DataChangeKind.DeleteItem,
        Key = instanceId,
    };

    public static DataChange ForLog(AssetLogEntry log) => new()
    {
        Kind = DataChangeKind.AppendLog,
        Key = log.PlayerId,
        Log = log,
    };

    public static DataChange ForPosition(long playerId, int mapId, float x, float z) => new()
    {
        Kind = DataChangeKind.UpdatePosition,
        Key = playerId,
        MapId = mapId,
        X = x,
        Z = z,
        Version = VersionClock.Next(),
    };

    public static DataChange ForProgress(long playerId, int level, long exp) => new()
    {
        Kind = DataChangeKind.UpdateProgress,
        Key = playerId,
        Level = level,
        Exp = exp,
        Version = VersionClock.Next(),
    };

    public static DataChange ForEquip(long playerId, IReadOnlyDictionary<EquipSlot, ItemInstance> equip)
    {
        int n = equip?.Count ?? 0;
        var slots = new EquipSlot[n];
        var ids = new long[n];

        if (n > 0)
        {
            int i = 0;
            foreach (var kv in equip)
            {
                slots[i] = kv.Key;
                ids[i] = kv.Value.Id;
                i++;
            }
        }

        return new DataChange
        {
            Kind = DataChangeKind.UpsertEquip,
            Key = playerId,
            EquipSlots = slots,
            EquipInstanceIds = ids,
        };
    }
}

public enum Ack : byte
{
    Ok = 0,
    Accepted = 1,
    Busy = 2,
    Failed = 3,
    Stale = 4,
}

/// <summary>
/// 普通变更按字段归属合并，流水逐条保留。后台写失败时保留队列，
/// 只有写入确认且未被新快照替代的记录才能移除。
/// </summary>
public sealed partial class DataService : IDisposable
{
    public const int HighWatermark = 20000;      // 队列上限（背压阈值）
    public const int FlushIntervalMs = 200;      // 攒批窗口
    public const int FlushBatchSize = 2000;      // 单批上限

    private const int BatchBytes = RpcClient.MaxPayloadBytes - 4096;
    private readonly IDataWriter _writer;

    public System.Threading.Tasks.Task<AssetReceipt> SubmitAsync(AssetBatchWire batch)
        => ((IAssetWriter)_writer).SubmitAsync(batch);
    private readonly record struct ChangeKey(DataChangeKind Kind, long Id);
    private sealed record Entry(ChangeKey Key, DataChangeWire Wire, int Bytes);
    private readonly Dictionary<ChangeKey, Entry> _pending = new();
    private readonly object _lock = new();
    // 同一玩家的紧急写由 Base 串行提交。不同玩家可以并发，后台刷盘与紧急写互斥。
    private readonly ReaderWriterLockSlim _writeGate = new();
    private long _logSequence;

    private Thread _worker;
    private volatile bool _running;
    private volatile bool _degraded;

    // ---------------- 指标 ----------------
    private long _enqueued;
    private long _merged;
    private long _flushed;
    private long _failed;
    private long _busy;
    private long _dropped;
    private long _oversize;
    private long _urgent;
    private long _lastFlushMs;

    /// <param name="writer">默认本地直写；拆进程后传 <see cref="RemoteDataWriter"/>。</param>
    public DataService(string connectionString, IDataWriter writer = null)
    {
        _writer = writer ?? new MySqlDataWriter(connectionString);
    }

    public bool Degraded => _degraded || Array.Exists(_lanes, lane => lane.Failed);

    public string Stats =>
        $"queued={_enqueued} merged={_merged} flushed={_flushed} urgent={_urgent} " +
        $"failed={_failed} busy={_busy} dropped={Interlocked.Read(ref _dropped)} oversize={_oversize} pending={Pending} degraded={Degraded} " +
        $"lastFlush={_lastFlushMs}ms {PositionStats()}";

    public int Pending { get { lock (_lock) return _pending.Count + _positions.Count; } }
    private int LegacyPending
    {
        get { lock (_lock) return _pending.Count; }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        if (_writer is IPositionWriter)
            _positionWorker = System.Threading.Tasks.Task.WhenAll(Array.ConvertAll(_lanes, FlushPositionsAsync));

        _worker = new Thread(WorkerLoop)
        {
            Name = "data-flusher",
            IsBackground = true,
        };
        _worker.Start();
    }

    // ================================================================
    //  写入入口
    // ================================================================

    private Entry Snapshot(DataChange change)
    {
        var wire = DataWireConvert.ToWire(change);
        if (wire.Item?.Affixes != null) wire.Item.Affixes = (byte[])wire.Item.Affixes.Clone();
        if (wire.EquipInstanceIds != null) wire.EquipInstanceIds = (long[])wire.EquipInstanceIds.Clone();

        // DataBatchWire.Changes 是字段 1，每条最多额外 1 字节 tag 和 5 字节长度。
        long bytes = Serializer.Measure(wire).Length + 6;
        if (bytes > BatchBytes)
        {
            Interlocked.Increment(ref _oversize);
            return null;
        }

        var key = change.Kind switch
        {
            DataChangeKind.AppendLog => new ChangeKey(change.Kind, Interlocked.Increment(ref _logSequence)),
            DataChangeKind.DeleteItem => new ChangeKey(DataChangeKind.UpsertItem, change.Key),
            _ => new ChangeKey(change.Kind, change.Key)
        };
        return new Entry(key, wire, (int)bytes);
    }

    public Ack Enqueue(DataChange c)
    {
        if (c == null || c.Kind == DataChangeKind.TradeSettlement) return Ack.Failed;
        var entry = Snapshot(c);
        if (entry == null) return Ack.Failed;
        lock (_lock)
        {
            bool replace = _pending.TryGetValue(entry.Key, out var previous);
            if (replace && c.Kind == DataChangeKind.UpdatePosition && previous.Wire.Version >= entry.Wire.Version)
            {
                if (previous.Wire.Version > entry.Wire.Version) return Ack.Stale;
                return previous.Wire.MapId == c.MapId && previous.Wire.X == c.X && previous.Wire.Z == c.Z
                    ? Ack.Accepted : Ack.Failed;
            }
            if (replace || _pending.Count + _positions.Count < HighWatermark)
            {
                if (replace) Interlocked.Increment(ref _merged);
                _pending[entry.Key] = entry;
                Interlocked.Increment(ref _enqueued);
                return Ack.Accepted;
            }
            Interlocked.Increment(ref _busy);
            if (c.Kind == DataChangeKind.UpdatePosition)
            {
                Interlocked.Increment(ref _dropped);
                return Ack.Busy;
            }
        }

        // 不能在队列锁内等待 I/O，沿用已冻结的快照。
        return WriteEntries(new[] { entry });
    }

    public long Dropped => Interlocked.Read(ref _dropped);

    public Ack WriteUrgent(DataChange c) => WriteAtomic(c);

    /// <summary>一次提交对应一个数据库事务，禁止拆分一笔资产操作。</summary>
    public Ack WriteAtomic(params DataChange[] changes)
    {
        if (changes == null || changes.Length == 0) return Ack.Failed;
        var entries = new Entry[changes.Length];
        int remaining = BatchBytes;
        for (int i = 0; i < changes.Length; i++)
        {
            if (changes[i] == null) return Ack.Failed;
            var entry = Snapshot(changes[i]);
            if (entry == null) return Ack.Failed;
            if ((remaining -= entry.Bytes) < 0)
            {
                Interlocked.Increment(ref _oversize);
                return Ack.Failed;
            }
            entries[i] = entry;
        }

        return WriteEntries(entries);
    }

    private Ack WriteEntries(Entry[] entries)
    {
        Interlocked.Increment(ref _urgent);
        _writeGate.EnterReadLock();
        try
        {
            var older = new List<Entry>();
            lock (_lock)
                foreach (var e in entries)
                    if (_pending.TryGetValue(e.Key, out var old)) older.Add(old);

            if (!Commit(entries, 0, entries.Length)) return Ack.Failed;
            Confirm(older, 0, older.Count);
            return Ack.Ok;
        }
        finally { _writeGate.ExitReadLock(); }
    }

    private bool Commit(IReadOnlyList<Entry> entries, int start, int count)
    {
        try
        {
            var batch = new DataChange[count];
            for (int i = 0; i < count; i++)
                batch[i] = DataWireConvert.FromWire(entries[start + i].Wire);
            if (_writer.Write(batch) != count)
                throw new InvalidOperationException("Incomplete data batch");
            Interlocked.Add(ref _flushed, count);
            _degraded = false;
            return true;
        }
        catch (Exception ex)
        {
            if (!_degraded) Console.Error.WriteLine($"[data] commit failed count={count} {ex.Message}");
            Interlocked.Add(ref _failed, count);
            _degraded = true;
            return false;
        }
    }

    private void Confirm(IReadOnlyList<Entry> entries, int start, int count)
    {
        lock (_lock)
        {
            for (int i = start; i < start + count; i++)
            {
                var entry = entries[i];
                if (_pending.TryGetValue(entry.Key, out var current) && ReferenceEquals(entry, current))
                    _pending.Remove(entry.Key);
            }
        }
    }

    private void WorkerLoop()
    {
        while (_running)
        {
            Thread.Sleep(FlushIntervalMs);

            try { FlushOnce(); }
            catch (Exception) { /* 已记 failed，下轮重试 */ }
        }
    }

    /// <summary>把当前队列刷一次。返回本次写入条数。</summary>
    public int FlushOnce()
    {
        if (LegacyPending == 0) return 0;
        _writeGate.EnterWriteLock();
        long start = Environment.TickCount64;
        try
        {
            var entries = new List<Entry>(FlushBatchSize);
            lock (_lock)
            {
                foreach (var entry in _pending.Values)
                {
                    entries.Add(entry);
                    if (entries.Count == FlushBatchSize) break;
                }
            }

            int written = 0;
            while (written < entries.Count)
            {
                int end = written, bytes = 0;
                while (end < entries.Count && bytes + entries[end].Bytes <= BatchBytes)
                    bytes += entries[end++].Bytes;
                if (!Commit(entries, written, end - written)) break;
                Confirm(entries, written, end - written);
                written = end;
            }
            return written;
        }
        finally
        {
            Interlocked.Exchange(ref _lastFlushMs, Environment.TickCount64 - start);
            _writeGate.ExitWriteLock();
        }
    }

    /// <summary>排空通用队列。会话位置由各分区在 Dispose 时独立排空。</summary>
    public int FlushAll()
    {
        int total = 0;
        for (int i = 0; i < 100 && LegacyPending > 0; i++)
        {
            total += FlushOnce();
            if (LegacyPending == 0) break;
            Thread.Sleep(50);
        }
        return total;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _running = false;
            foreach (var lane in _lanes) lane.Signal();
        }
        _worker?.Join();
        _positionWorker?.GetAwaiter().GetResult();
        if (_positions.Count > 0) Console.Error.WriteLine($"[positions] shutdown {PositionStats()}");
        foreach (var lane in _lanes) lane.Wake.Dispose();
        FlushAll();
        if (Pending != 0) Console.Error.WriteLine($"[data] shutdown with {Pending} unconfirmed changes");
        _writeGate.Dispose();
        (_writer as IDisposable)?.Dispose();
    }
}
/// <summary>
/// 单调版本时钟：给"进度/位置"这类可被旧快照覆盖的数据打版本。
/// <para>
/// 取 <c>max(上次+1, 当前毫秒)</c>，只保证进程内递增。跨会话位置另用持久化的代次和序号。
/// 写库侧用 <c>WHERE progressVersion &lt; @v</c> 丢弃过期写入，因此重试/回刷不会把旧值写回去。
/// </para>
/// </summary>
public static class VersionClock
{
    private static long _last;

    public static long Next()
    {
        while (true)
        {
            long cur = Interlocked.Read(ref _last);
            long next = Math.Max(cur + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (Interlocked.CompareExchange(ref _last, next, cur) == cur) return next;
        }
    }

    /// <summary>测试用：把时钟推到至少 value。</summary>
    public static void EnsureAbove(long value)
    {
        while (true)
        {
            long cur = Interlocked.Read(ref _last);
            if (cur >= value) return;
            if (Interlocked.CompareExchange(ref _last, value, cur) == cur) return;
        }
    }
}
