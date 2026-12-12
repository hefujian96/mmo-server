using System;
using System.Collections.Generic;
using System.Threading;
using MySqlConnector;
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
}

/// <summary>一条待落库的变更。</summary>
public sealed class DataChange
{
    public DataChangeKind Kind;
    public long Key;
    public PlayerData Player;
    public long OwnerId;
    public ItemInstance Item;
    public AssetLogEntry Log;

    // 轻量变更（位置/经验/装备）只带必要字段，不传整份 PlayerData
    public int MapId;
    public float X;
    public float Z;
    public int Level;
    public long Exp;
    public EquipSlot[] EquipSlots;
    public long[] EquipInstanceIds;

    public static DataChange ForPlayer(PlayerData p) => new()
    {
        Kind = DataChangeKind.UpsertPlayer,
        Key = p.PlayerId,
        Player = p,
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
    };

    public static DataChange ForProgress(long playerId, int level, long exp) => new()
    {
        Kind = DataChangeKind.UpdateProgress,
        Key = playerId,
        Level = level,
        Exp = exp,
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
}

/// <summary>
/// 数据服务。
/// <para>
/// 五条规则（对应设计 §2.3）：
/// ① **攒批**：200ms 或 2000 条一次写
/// ② **合并**：同 (Kind, Key) 只留最后一次（位置类数据每秒变几十次）
/// ③ **分级**：物品/金币走 urgent 立即写；位置/HP 走 batch
/// ④ **背压**：队列超阈值返回 Busy，上游降速
/// ⑤ **兜底**：DB 不可用 → 降级为同步直写（慢但正确）
/// </para>
/// <para>
/// 运行在 Base 进程里做攒批，通过 <see cref="IDataWriter"/> 落库：
/// 本地直写（<see cref="MySqlDataWriter"/>）或远程 RPC（<see cref="RemoteDataWriter"/> → DataHost）。
/// </para>
/// </summary>
public sealed class DataService : IDisposable
{
    public const int HighWatermark = 20000;      // 队列上限（背压阈值）
    public const int FlushIntervalMs = 200;      // 攒批窗口
    public const int FlushBatchSize = 2000;      // 单批上限

    private readonly string _connectionString;
    private readonly IDataWriter _writer;

    /// <summary>待写队列：用字典做"合并"，同 key 覆盖。</summary>
    private readonly Dictionary<long, DataChange> _pending = new();
    private readonly object _lock = new();

    private readonly List<DataChange> _drain = new();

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
    private long _lastDropLogMs;
    private long _urgent;
    private long _lastFlushMs;

    /// <param name="writer">默认本地直写；拆进程后传 <see cref="RemoteDataWriter"/>。</param>
    public DataService(string connectionString, IDataWriter writer = null)
    {
        _connectionString = connectionString;
        _writer = writer ?? new MySqlDataWriter(connectionString);
    }

    public bool Degraded => _degraded;

    public string Stats =>
        $"queued={_enqueued} merged={_merged} flushed={_flushed} urgent={_urgent} " +
        $"failed={_failed} busy={_busy} dropped={Interlocked.Read(ref _dropped)} pending={Pending} degraded={_degraded} " +
        $"lastFlush={_lastFlushMs}ms";

    public int Pending
    {
        get { lock (_lock) return _pending.Count; }
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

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

    /// <summary>普通写入：进队列，等攒批。（位置 / HP）</summary>
    /// <summary>
    /// 普通写入：进队列，等攒批。
    ///
    /// <para>
    /// **背压语义（显式约定，别当成"随便丢"）**：
    /// <list type="bullet">
    /// <item>关键变更（<c>UpsertPlayer</c> 金币/等级、<c>UpdateProgress</c> 经验）→ 队列满时**兜底直写**，永不丢；</item>
    /// <item>可丢变更（<c>UpdatePosition</c> 位置、<c>AppendLog</c> 流水）→ 返回 <see cref="Ack.Busy"/>，由调用方丢弃并计数；</item>
    /// <item>物品/装备走 <see cref="WriteUrgent"/>，不经过这里。</item>
    /// </list>
    /// </para>
    /// </summary>
    public Ack Enqueue(DataChange c)
    {
        if (c == null) return Ack.Failed;

        if (_degraded)
            return WriteDirect(c) ? Ack.Ok : Ack.Failed;

        lock (_lock)
        {
            if (_pending.Count >= HighWatermark)
            {
                Interlocked.Increment(ref _busy);

                // 关键变更不能丢：队列满时兜底直写（宁可慢一次，也不能回档丢金币/经验）
                if (c.Kind == DataChangeKind.UpsertPlayer
                    || c.Kind == DataChangeKind.UpdateProgress)
                    return WriteDirect(c) ? Ack.Ok : Ack.Failed;

                // 可丢变更：显式丢弃并计数（位置丢一帧无感；流水丢一条不影响正确性）
                Interlocked.Increment(ref _dropped);
                LogDropped(c.Kind);
                return Ack.Busy;
            }

            long key = MergeKey(c);
            if (_pending.ContainsKey(key)) Interlocked.Increment(ref _merged);

            _pending[key] = c;
            Interlocked.Increment(ref _enqueued);
        }

        return Ack.Accepted;
    }

    /// <summary>丢弃计数（背压时被丢掉的可丢变更条数）。</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>丢包告警限流：每 10 秒最多打一条，避免刷屏。</summary>
    private void LogDropped(DataChangeKind kind)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastDropLogMs);

        if (now - last < 10_000) return;
        if (Interlocked.CompareExchange(ref _lastDropLogMs, now, last) != last) return;

        Console.WriteLine($"[data] 队列已满({HighWatermark})，丢弃可丢变更 kind={kind} " +
                 $"累计 dropped={Dropped} failed={Interlocked.Read(ref _failed)} degraded={_degraded}");
    }

    /// <summary>关键写入：**同步等落库**。（物品 / 金币）</summary>
    public Ack WriteUrgent(DataChange c)
    {
        if (c == null) return Ack.Failed;
        Interlocked.Increment(ref _urgent);
        return WriteDirect(c) ? Ack.Ok : Ack.Failed;
    }

    private static long MergeKey(DataChange c)
        => ((long)c.Kind << 56) ^ c.Key;

    private bool WriteDirect(DataChange c)
    {
        try
        {
            _writer.Write(new[] { c });
            Interlocked.Increment(ref _flushed);
            return true;
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _failed);
            _degraded = true;
            return false;
        }
    }

    // ================================================================
    //  后台刷盘
    // ================================================================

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
        _drain.Clear();

        lock (_lock)
        {
            if (_pending.Count == 0) return 0;

            int n = 0;
            foreach (var kv in _pending)
            {
                _drain.Add(kv.Value);
                if (++n >= FlushBatchSize) break;
            }

            for (int i = 0; i < _drain.Count; i++)
                _pending.Remove(MergeKey(_drain[i]));
        }

        if (_drain.Count == 0) return 0;

        int written = 0;
        try
        {
            written = _writer.Write(_drain);
            Interlocked.Add(ref _flushed, written);
            _degraded = false;
            _lastFlushMs = _drain.Count;
        }
        catch (Exception)
        {
            Interlocked.Add(ref _failed, _drain.Count);
            _degraded = true;

            // 写失败要放回队列，不能丢
            lock (_lock)
            {
                for (int i = 0; i < _drain.Count; i++)
                {
                    var c = _drain[i];
                    long key = MergeKey(c);
                    if (!_pending.ContainsKey(key)) _pending[key] = c;
                }
            }
        }

        _drain.Clear();
        return written;
    }

    /// <summary>关服 / 下线：把队列全部刷完。</summary>
    public int FlushAll()
    {
        int total = 0;
        for (int i = 0; i < 100 && Pending > 0; i++)
        {
            total += FlushOnce();
            if (Pending == 0) break;
            Thread.Sleep(50);
        }
        return total;
    }

    public void Dispose()
    {
        _running = false;
        try { FlushAll(); } catch { }
        _worker?.Join(2000);
        (_writer as IDisposable)?.Dispose();
    }
}
