using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using Mmo.Core.Diagnostics;
using Mmo.Game.Items;
using Mmo.Server.Data;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;

namespace Mmo.Server.Core.Base;

/// <summary>Base 资产缓存。RPC 由玩家车道串行调度，事务确认后才发布候选数据。</summary>
public sealed partial class AssetService : IAssetService, IDisposable
{
    private readonly PlayerDataRepository _repo;
    private readonly DataService _data;
    private readonly ItemConfig _items;

    private readonly ConcurrentDictionary<long, PlayerData> _cache = new();
    private readonly ConcurrentDictionary<long, long> _lastAccess = new();
    private const long IdleMs = 5 * 60_000;

    public IEnumerable<long> IdlePlayers(long now)
    {
        foreach (var entry in _lastAccess)
            if (now - entry.Value >= IdleMs) yield return entry.Key;
    }

    // 只从玩家车道调用。等待入队时可能有新请求到达，需要再次确认最后访问时间。
    public bool EvictIfIdle(long pid, long now)
    {
        if (!_lastAccess.TryGetValue(pid, out var stamp) || now - stamp < IdleMs ||
            !_lastAccess.TryRemove(new KeyValuePair<long, long>(pid, stamp))) return false;
        return _cache.TryRemove(pid, out _);
    }

    /// <summary>按玩家分片，同一玩家串行，分片数量不随历史玩家数增长。</summary>
    private readonly object[] _locks = Enumerable.Range(0, 4096).Select(_ => new object()).ToArray();

    private readonly SemaphoreSlim[] _loadGates = Enumerable.Range(0, 4096).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private SemaphoreSlim LoadGate(long playerId) => _loadGates[(uint)playerId % _loadGates.Length];

    private readonly bool _checkVersions;

    public AssetService(PlayerDataRepository repo, DataService data, ItemConfig items, bool checkVersions = false)
    {
        _checkVersions = checkVersions;
        _repo = repo;
        _data = data;
        _items = items;
    }

    public ItemConfig Items => _items;

    /// <summary>关键写失败次数（物品/金币）。这些写失败意味着数据真的丢了，必须可见。</summary>
    private long _urgentFailures;

    public long UrgentFailures => Interlocked.Read(ref _urgentFailures);

    private int Commit(PlayerData p, params DataChange[] changes)
    {
        if (_data.WriteAtomic(changes) == Ack.Ok) return ErrorCode.Ok;

        // 超时可能发生在提交之后。丢弃未经确认的缓存，避免下线时再把它存回。
        _cache.TryRemove(new KeyValuePair<long, PlayerData>(p.PlayerId, p));
        Interlocked.Increment(ref _urgentFailures);
        Log.Error($"[base] 资产事务未确认 pid={p.PlayerId} changes={changes.Length}");
        return ErrorCode.SystemErr;
    }

    public DataService Data => _data;

    private object LockOf(long playerId) => _locks[(uint)playerId % _locks.Length];

    // ================================================================
    //  加载（双检：只有首次加载才查库，且不占全局锁）
    // ================================================================

    public PlayerData Get(long playerId)
    {
        _lastAccess[playerId] = Environment.TickCount64;
        if (_cache.TryGetValue(playerId, out var cached)) return cached;

        var gate = LoadGate(playerId);
        gate.Wait();
        try
        {
            if (_cache.TryGetValue(playerId, out cached)) return cached;

            var loaded = _repo.Load(playerId);
            if (loaded != null) _cache[playerId] = loaded;
            return loaded;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// 预热加载（异步）：保证玩家数据已在缓存里，**不阻塞 RPC 车道线程**。
    /// <para>
    /// 同步和异步加载共用分片 <see cref="SemaphoreSlim"/>：同一玩家的并发首访只会查一次库，其余等它加载完。
    /// </para>
    /// </summary>
    public async Task<PlayerData> GetAsync(long playerId)
    {
        _lastAccess[playerId] = Environment.TickCount64;
        if (_cache.TryGetValue(playerId, out var cached))
        {
            // 多 Base 部署按库中已提交版本复核本地缓存。并发写入仍由 Data 的条件更新裁决。
            if (!_checkVersions || await _repo.ReadAssetVersionAsync(playerId).ConfigureAwait(false) == cached.AssetVersion)
                return cached;
            _cache.TryRemove(new KeyValuePair<long, PlayerData>(playerId, cached));
        }

        var gate = LoadGate(playerId);
        await gate.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_cache.TryGetValue(playerId, out cached)) return cached;

            var loaded = await _repo.LoadAsync(playerId).ConfigureAwait(false);
            if (loaded != null) _cache[playerId] = loaded;

            return loaded;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>资产操作成功时已提交。下线只移除缓存，避免全包重写覆盖已提交的新数据。</summary>
    public void Unload(long playerId)
    {
        lock (LockOf(playerId))
        {
            var gate = LoadGate(playerId);
            gate.Wait();
            try
            {
                _cache.TryRemove(playerId, out _);
                _lastAccess.TryRemove(playerId, out _);
            }
            finally { gate.Release(); }
        }
    }

    /// <summary>当前在线的玩家数据（快照用）。</summary>
    public IEnumerable<PlayerData> SnapshotAll() => _cache.Values.ToList();

    public int CachedCount => _cache.Count;

    // ================================================================
    //  物品
    // ================================================================

    // 进程内同步接口复用相同的规则。跨进程资产命令统一走 ExecuteAsync。
    private int Run(long pid, Func<AssetDraft, int> apply)
    {
        lock (LockOf(pid))
        {
            var p = Get(pid);
            if (p == null) return ErrorCode.PlayerNotFound;
            var draft = new AssetDraft(p, _items);
            int code = apply(draft);
            return code == ErrorCode.Ok && draft.Changes.Length > 0 ? Commit(p, draft.Changes) : code;
        }
    }

    public int AddItem(long playerId, int tid, int num, string reason, string traceId)
        => Run(playerId, d => d.AddItem(playerId, tid, num, reason, traceId));

    public int AddCoin(long playerId, long delta, string reason, string traceId)
        => Run(playerId, d => d.AddCoin(playerId, delta, reason, traceId));

    public int Settle(long playerId, RpcTradeSettlement op, string traceId)
        => Run(playerId, d => d.Settle(playerId, op, traceId));

    public int ApplyReward(long playerId, long coin, int tid, int num, string reason, string traceId)
        => Run(playerId, d => d.ApplyReward(playerId, coin, tid, num, reason, traceId));

    public int Destroy(long playerId, long instanceId, int num, string traceId)
        => Run(playerId, d => d.Destroy(playerId, instanceId, num, traceId));

    public int Escrow(long playerId, long instanceId, out int tid, out int num)
    {
        int t = 0, n = 0;
        int code = Run(playerId, d => d.Escrow(playerId, instanceId, out t, out n));
        tid = t;
        num = n;
        return code;
    }

    public int Equip(long playerId, long instanceId, string traceId)
        => Run(playerId, d => d.Equip(playerId, instanceId, traceId));

    public int Unequip(long playerId, byte slot, string traceId)
        => Run(playerId, d => d.Unequip(playerId, slot, traceId));

    public const int MaxStrengthen = AssetDraft.MaxStrengthen;

    public int Strengthen(long playerId, long instanceId, out int newLevel, out long cost)
    {
        int level = 0;
        long amount = 0;
        int code = Run(playerId, d => d.Strengthen(playerId, instanceId, out level, out amount));
        newLevel = level;
        cost = amount;
        return code;
    }

    // ================================================================
    //  查询
    // ================================================================
    public ResBackpack GetBackpack(long playerId)
    {
        var p = Get(playerId);
        if (p == null) return new ResBackpack { Code = ErrorCode.PlayerNotFound };

        return BuildBackpack(p);
    }

    public void GetEquipSummary(long playerId, out int attack, out int defense, out int maxHp)
    {
        var p = Get(playerId);
        attack = p?.EquipAttack ?? 0;
        defense = p?.EquipDefense ?? 0;
        maxHp = p?.MaxHp ?? 0;
    }

    public ResBackpack BuildBackpack(PlayerData p)
    {
        var list = new List<ItemSlot>();

        lock (LockOf(p.PlayerId))
        {
            foreach (var it in p.Bag.All)
                list.Add(ToSlot(it, 0));

            foreach (var kv in p.Equip)
                list.Add(ToSlot(kv.Value, (byte)kv.Key));
        }

        return new ResBackpack
        {
            Code = ErrorCode.Ok,
            Coin = p.Coin,
            Items = list.ToArray(),
            Capacity = p.Bag.Capacity,
        };
    }

    private static ItemSlot ToSlot(ItemInstance it, byte equipSlot) => new()
    {
        InstanceId = it.Id,
        Tid = it.Tid,
        Num = it.Num,
        Strengthen = it.Strengthen,
        Bound = it.Bound,
        EquipSlot = equipSlot,
    };

    // ================================================================
    //  落库
    // ================================================================

    public void SaveAll(PlayerData p, bool urgent)
    {
        if (p == null) return;

        foreach (var c in _repo.BuildChanges(p))
        {
            if (urgent) _data.WriteUrgent(c);
            else _data.Enqueue(c);
        }

        var equipChange = DataChange.ForEquip(p.PlayerId, p.Equip);
        if (urgent) _data.WriteUrgent(equipChange);
        else _data.Enqueue(equipChange);
    }

    public void Dispose()
    {
        _cache.Clear();
        _lastAccess.Clear();
        foreach (var gate in _loadGates) gate.Dispose();
    }
}
