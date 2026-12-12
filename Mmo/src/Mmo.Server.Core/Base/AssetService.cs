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
/// ② 每个玩家一把锁（同一个玩家串行，不同玩家并行）
/// ③ **绝不在锁内做 DB IO**（加载时用双检锁，只有首次加载才进锁）
/// </para>
/// </summary>
public sealed class AssetService : IAssetService, IDisposable
{
    private readonly PlayerDataRepository _repo;
    private readonly DataService _data;
    private readonly ItemConfig _items;

    private readonly ConcurrentDictionary<long, PlayerData> _cache = new();

    /// <summary>每玩家一把锁：同一个玩家串行，不同玩家并行。</summary>
    private readonly ConcurrentDictionary<long, object> _locks = new();

    /// <summary>每玩家一把异步加载闸（同一玩家并发首访只查一次库）。</summary>
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _loadGates = new();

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

    /// <summary>关键写（物品/金币/装备）：失败记 Error 并计数，成功返回 true。</summary>
    private bool WriteUrgentTracked(DataChange c)
    {
        var ack = _data.WriteUrgent(c);
        if (ack != Ack.Failed) return true;

        Interlocked.Increment(ref _urgentFailures);
        Log.Error($"[base] 关键写失败 kind={c.Kind}（物品/金币可能丢失，见 data failed 计数）");
        return false;
    }

    public DataService Data => _data;

    private object LockOf(long playerId) => _locks.GetOrAdd(playerId, static _ => new object());

    // ================================================================
    //  加载（双检：只有首次加载才查库，且不占全局锁）
    // ================================================================

    public PlayerData Get(long playerId)
    {
        if (_cache.TryGetValue(playerId, out var cached)) return cached;

        lock (LockOf(playerId))
        {
            if (_cache.TryGetValue(playerId, out cached)) return cached;

            var loaded = _repo.Load(playerId);
            if (loaded != null) _cache[playerId] = loaded;
            return loaded;
        }
    }

    /// <summary>
    /// 预热加载（异步）：保证玩家数据已在缓存里，**不阻塞 RPC 车道线程**。
    /// <para>
    /// 每玩家一把 <see cref="SemaphoreSlim"/>：同一玩家的并发首访只会查一次库，其余等它加载完。
    /// handler 的推荐写法是 <c>await GetAsync(pid)</c> 之后再走同步的 AddItem/AddCoin（此时必是缓存命中）。
    /// </para>
    /// </summary>
    public async Task<PlayerData> GetAsync(long playerId)
    {
        if (_cache.TryGetValue(playerId, out var cached)) return cached;

        var gate = _loadGates.GetOrAdd(playerId, static _ => new SemaphoreSlim(1, 1));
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

    /// <summary>下线：推给 DataService 并移出缓存。</summary>
    public void Unload(long playerId)
    {
        if (!_cache.TryRemove(playerId, out var p)) return;

        SaveAll(p, urgent: true);
        _locks.TryRemove(playerId, out _);
    }

    /// <summary>当前在线的玩家数据（快照用）。</summary>
    public IEnumerable<PlayerData> SnapshotAll() => _cache.Values.ToList();

    public int CachedCount => _cache.Count;

    // ================================================================
    //  物品
    // ================================================================

    public int AddItem(long playerId, int tid, int num, string reason, string traceId)
    {
        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        lock (LockOf(playerId))
        {
            if (!p.AddItem(tid, num, _items, out var added))
                return ErrorCode.BagFull;

            _data.WriteUrgent(DataChange.ForItem(playerId, added));
            _data.Enqueue(DataChange.ForPlayer(p));
            _data.Enqueue(DataChange.ForLog(
                AssetLogEntry.Item(traceId, playerId, AssetOp.Gain, added.Id, tid, num, reason)));

            return ErrorCode.Ok;
        }
    }

    public int AddCoin(long playerId, long delta, string reason, string traceId)
    {
        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        lock (LockOf(playerId))
        {
            if (!p.AddCoin(delta)) return ErrorCode.NotEnoughCoin;

            _data.Enqueue(DataChange.ForPlayer(p));
            _data.Enqueue(DataChange.ForLog(AssetLogEntry.Coin(traceId, playerId, delta, reason)));
            return ErrorCode.Ok;
        }
    }

    public int Destroy(long playerId, long instanceId, int num, string traceId)
    {
        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        lock (LockOf(playerId))
        {
            var item = p.Bag.Get(instanceId);
            if (item == null) return ErrorCode.ItemNotFound;

            int take = num <= 0 ? item.Num : Math.Min(num, item.Num);
            int tid = item.Tid;

            if (!p.ConsumeItem(instanceId, take)) return ErrorCode.NotEnoughItem;

            if (p.Bag.Get(instanceId) == null)
                _data.Enqueue(DataChange.ForItemDelete(instanceId));
            else
                _data.WriteUrgent(DataChange.ForItem(playerId, p.Bag.Get(instanceId)));

            _data.Enqueue(DataChange.ForPlayer(p));
            _data.Enqueue(DataChange.ForLog(
                AssetLogEntry.Item(traceId, playerId, AssetOp.Destroy, instanceId, tid, -take, "destroy")));

            return ErrorCode.Ok;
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

        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        var item = p.Bag.Get(instanceId);
        if (item == null) return ErrorCode.ItemNotFound;

        tid = item.Tid;
        num = item.Num;

        return Destroy(playerId, instanceId, num, Trace.Next());
    }

    // ================================================================
    //  装备
    // ================================================================

    public int Equip(long playerId, long instanceId, string traceId)
    {
        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        lock (LockOf(playerId))
        {
            var before = p.Bag.Get(instanceId);
            if (before == null) return ErrorCode.ItemNotFound;
            int tid = before.Tid;

            if (!p.TryEquip(instanceId, _items, out int err)) return err;

            p.ApplyEquipStats(_items);
            _data.WriteUrgent(DataChange.ForEquip(playerId, p.Equip));

            foreach (var kv in p.Equip) _data.WriteUrgent(DataChange.ForItem(playerId, kv.Value));
            _data.Enqueue(DataChange.ForPlayer(p));

            _data.Enqueue(DataChange.ForLog(
                AssetLogEntry.Item(traceId, playerId, AssetOp.Equip, instanceId, tid, 0, "equip")));

            return ErrorCode.Ok;
        }
    }

    public int Unequip(long playerId, byte slot, string traceId)
    {
        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        lock (LockOf(playerId))
        {
            if (!p.Equip.TryGetValue((EquipSlot)slot, out var item)) return ErrorCode.ItemNotFound;
            int tid = item.Tid;

            if (!p.TryUnequip((EquipSlot)slot, out int err)) return err;

            p.ApplyEquipStats(_items);
            _data.WriteUrgent(DataChange.ForEquip(playerId, p.Equip));

            _data.WriteUrgent(DataChange.ForItem(playerId, item));
            _data.Enqueue(DataChange.ForPlayer(p));

            _data.Enqueue(DataChange.ForLog(
                AssetLogEntry.Item(traceId, playerId, AssetOp.Unequip, item.Id, tid, 0, "unequip")));

            return ErrorCode.Ok;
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

        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        lock (LockOf(playerId))
        {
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

            _data.WriteUrgent(DataChange.ForItem(playerId, item));

            if (equipped)
            {
                p.ApplyEquipStats(_items);
                _data.WriteUrgent(DataChange.ForEquip(playerId, p.Equip));
                _data.Enqueue(DataChange.ForPlayer(p));
            }

            _data.Enqueue(DataChange.ForLog(
                AssetLogEntry.Item(Trace.Next(), playerId, AssetOp.Equip, instanceId, item.Tid, 0, "strengthen")));

            return ErrorCode.Ok;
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
        foreach (var kv in _cache)
        {
            try { SaveAll(kv.Value, urgent: true); }
            catch (Exception ex) { Log.Warn($"[asset] flush failed pid={kv.Key}: {ex.Message}"); }
        }
        _cache.Clear();
        _locks.Clear();
    }
}
