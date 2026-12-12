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

/// <summary>
/// 资产服务：背包 / 装备 / 金币。
/// <para>
/// **所有资产变更都经过这里**，这样：
/// ① 每个变更都能记流水（可追溯）
/// ② 变更只在 Base 内串行（不会物品复制）
/// ③ 写库统一走 DataService（分级 + 批量）
/// </para>
/// <para>
/// **锁粒度**：
/// ① 缓存用 ConcurrentDictionary（查表无锁）
/// ② 固定分片锁，同一玩家始终进入相同分片
/// ③ 关键写在玩家锁内等待事务确认，其他玩家可并行提交
/// </para>
/// </summary>
public sealed class AssetService : IAssetService, IDisposable
{
    private readonly PlayerDataRepository _repo;
    private readonly DataService _data;
    private readonly ItemConfig _items;

    private readonly ConcurrentDictionary<long, PlayerData> _cache = new();

    /// <summary>按玩家分片，同一玩家串行，分片数量不随历史玩家数增长。</summary>
    private readonly object[] _locks = Enumerable.Range(0, 4096).Select(_ => new object()).ToArray();

    private readonly SemaphoreSlim[] _loadGates = Enumerable.Range(0, 4096).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private SemaphoreSlim LoadGate(long playerId) => _loadGates[(uint)playerId % _loadGates.Length];

    public AssetService(PlayerDataRepository repo, DataService data, ItemConfig items)
    {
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
    /// handler 的推荐写法是 <c>await GetAsync(pid)</c> 之后再走同步的 AddItem/AddCoin（此时必是缓存命中）。
    /// </para>
    /// </summary>
    public async Task<PlayerData> GetAsync(long playerId)
    {
        if (_cache.TryGetValue(playerId, out var cached)) return cached;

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
            try { _cache.TryRemove(playerId, out _); }
            finally { gate.Release(); }
        }
    }

    /// <summary>当前在线的玩家数据（快照用）。</summary>
    public IEnumerable<PlayerData> SnapshotAll() => _cache.Values.ToList();

    public int CachedCount => _cache.Count;

    // ================================================================
    //  物品
    // ================================================================

    public int AddItem(long playerId, int tid, int num, string reason, string traceId)
        => tid <= 0 || num <= 0 ? ErrorCode.InvalidParam : ApplyReward(playerId, 0, tid, num, reason, traceId);

    public int AddCoin(long playerId, long delta, string reason, string traceId)
        => ApplyReward(playerId, delta, 0, 0, reason, traceId);

    /// <summary>金币、实际变动的物品栈和流水通过一次 DataWriteBatch 同时落库。</summary>
    public int Settle(long playerId, RpcTradeSettlement op, string traceId)
    {
        if (op == null || !op.ValidFor(playerId)) return ErrorCode.InvalidParam;
        return ApplyReward(playerId, op.Coin, op.Tid, op.Num, op.Reason, traceId, op);
    }

    public int ApplyReward(long playerId, long coin, int tid, int num, string reason, string traceId)
        => ApplyReward(playerId, coin, tid, num, reason, traceId, null);

    private int ApplyReward(long playerId, long coin, int tid, int num, string reason, string traceId,
                            RpcTradeSettlement settlement)
    {
        if (tid < 0 || num < 0 || (tid == 0) != (num == 0)) return ErrorCode.InvalidParam;
        lock (LockOf(playerId))
        {
            var p = Get(playerId);
            if (p == null) return ErrorCode.PlayerNotFound;
            if (coin < -p.Coin || coin > long.MaxValue - p.Coin) return ErrorCode.NotEnoughCoin;

            var changes = new List<DataChange>(5);
            if (settlement != null)
                changes.Add(new DataChange { Kind = DataChangeKind.TradeSettlement, Key = playerId, Settlement = settlement });
            if (tid > 0)
            {
                var changed = new List<ItemInstance>();
                if (!p.AddItem(tid, num, _items, out var added, changed)) return ErrorCode.BagFull;
                foreach (var item in changed) changes.Add(DataChange.ForItem(playerId, item));
                changes.Add(DataChange.ForLog(
                    AssetLogEntry.Item(traceId, playerId, AssetOp.Gain, added.Id, tid, num, reason)));
            }
            if (coin != 0)
            {
                p.AddCoin(coin);
                changes.Add(DataChange.ForPlayer(p, p.Coin - coin));
                changes.Add(DataChange.ForLog(AssetLogEntry.Coin(traceId, playerId, coin, reason)));
            }
            return changes.Count == 0 ? ErrorCode.Ok : Commit(p, changes.ToArray());
        }
    }

    public int Destroy(long playerId, long instanceId, int num, string traceId)
    {
        lock (LockOf(playerId))
        {
            var p = Get(playerId);
            if (p == null) return ErrorCode.PlayerNotFound;
            var item = p.Bag.Get(instanceId);
            if (item == null) return ErrorCode.ItemNotFound;

            int take = num <= 0 ? item.Num : Math.Min(num, item.Num);
            int tid = item.Tid;

            if (!p.ConsumeItem(instanceId, take)) return ErrorCode.NotEnoughItem;

            var remaining = p.Bag.Get(instanceId);
            return Commit(p,
                remaining == null ? DataChange.ForItemDelete(instanceId) : DataChange.ForItem(playerId, remaining),
                DataChange.ForLog(AssetLogEntry.Item(traceId, playerId, AssetOp.Destroy, instanceId, tid, -take, "destroy")));
        }
    }

    /// <summary>
    /// 托管：把物品从背包原子扣走，返回它的 tid/num。
    /// <para>拍卖上架用它——**扣物品这件事只在 Base 里做**，Trade 不碰资产。</para>
    /// </summary>
    public int Escrow(long playerId, long instanceId, out int tid, out int num)
    {
        tid = 0;
        num = 0;

        lock (LockOf(playerId))
        {
            var p = Get(playerId);
            if (p == null) return ErrorCode.PlayerNotFound;
            var item = p.Bag.Get(instanceId);
            if (item == null) return ErrorCode.ItemNotFound;

            tid = item.Tid;
            num = item.Num;
            return Destroy(playerId, instanceId, num, Trace.Next());
        }
    }

    // ================================================================
    //  装备
    // ================================================================

    public int Equip(long playerId, long instanceId, string traceId)
    {
        lock (LockOf(playerId))
        {
            var p = Get(playerId);
            if (p == null) return ErrorCode.PlayerNotFound;
            var before = p.Bag.Get(instanceId);
            if (before == null) return ErrorCode.ItemNotFound;
            int tid = before.Tid;

            if (!p.TryEquip(instanceId, _items, out int err)) return err;

            p.ApplyEquipStats(_items);
            return Commit(p, DataChange.ForEquip(playerId, p.Equip), DataChange.ForPlayer(p, p.Coin),
                DataChange.ForItem(playerId, before),
                DataChange.ForLog(AssetLogEntry.Item(traceId, playerId, AssetOp.Equip, instanceId, tid, 0, "equip")));
        }
    }

    public int Unequip(long playerId, byte slot, string traceId)
    {
        lock (LockOf(playerId))
        {
            var p = Get(playerId);
            if (p == null) return ErrorCode.PlayerNotFound;
            if (!p.Equip.TryGetValue((EquipSlot)slot, out var item)) return ErrorCode.ItemNotFound;
            int tid = item.Tid;

            if (!p.TryUnequip((EquipSlot)slot, out int err)) return err;

            p.ApplyEquipStats(_items);
            return Commit(p, DataChange.ForEquip(playerId, p.Equip), DataChange.ForPlayer(p, p.Coin),
                DataChange.ForItem(playerId, item),
                DataChange.ForLog(AssetLogEntry.Item(traceId, playerId, AssetOp.Unequip, item.Id, tid, 0, "unequip")));
        }
    }

    /// <summary>强化等级上限（P0 固定 10）。</summary>
    public const int MaxStrengthen = 10;

    /// <summary>
    /// 装备强化：消耗金币提升强化等级。
    /// <para>P0 规则：cost = 100 × (当前强化 + 1)，上限 +10；强化只影响已装备的属性。</para>
    /// </summary>
    public int Strengthen(long playerId, long instanceId, out int newLevel, out long cost)
    {
        newLevel = 0;
        cost = 0;

        lock (LockOf(playerId))
        {
            var p = Get(playerId);
            if (p == null) return ErrorCode.PlayerNotFound;
            var item = p.Bag.Get(instanceId);
            bool equipped = false;

            if (item == null)
            {
                foreach (var kv in p.Equip)
                {
                    if (kv.Value.Id != instanceId) continue;
                    item = kv.Value;
                    equipped = true;
                    break;
                }
            }
            else
            {
                foreach (var kv in p.Equip)
                {
                    if (kv.Value.Id != instanceId) continue;
                    equipped = true;
                    break;
                }
            }

            if (item == null) return ErrorCode.ItemNotFound;

            newLevel = item.Strengthen;
            if (item.Strengthen >= MaxStrengthen) return ErrorCode.InvalidParam;

            cost = 100L * (item.Strengthen + 1);
            if (!p.AddCoin(-cost)) return ErrorCode.NotEnoughCoin;

            item.Strengthen++;
            newLevel = item.Strengthen;

            if (equipped) p.ApplyEquipStats(_items);
            string trace = Trace.Next();
            return Commit(p, DataChange.ForItem(playerId, item), DataChange.ForPlayer(p, p.Coin + cost),
                DataChange.ForLog(AssetLogEntry.Coin(trace, playerId, -cost, "strengthen")),
                DataChange.ForLog(AssetLogEntry.Item(trace, playerId, AssetOp.Equip, instanceId, item.Tid, 0, "strengthen")));
        }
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
        foreach (var gate in _loadGates) gate.Dispose();
    }
}
