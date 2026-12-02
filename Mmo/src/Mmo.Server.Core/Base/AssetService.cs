using System;
using System.Collections.Generic;
using Mmo.Core.Diagnostics;
using Mmo.Game.Items;
using Mmo.Server.Data;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;

namespace Mmo.Server.Core.Base;

/// <summary>
/// 资产服务（M3）：背包 / 装备 / 金币。
/// <para>
/// **所有资产变更都经过这里**，这样：
/// ① 每个变更都能记流水（可追溯）
/// ② 变更只在 Base 内串行（不会物品复制）
/// ③ 写库统一走 DataService（分级 + 批量）
/// </para>
/// <para>
/// 线程模型：M3 阶段由网关的 Task.Run 调用，所以这里用锁保护缓存字典；
/// 玩家数据本身在锁内操作，等价于"按 playerId 串行"。
/// </para>
/// </summary>
public sealed class AssetService : IAssetService, IDisposable
{
    private readonly PlayerDataRepository _repo;
    private readonly DataService _data;
    private readonly ItemConfig _items;

    private readonly Dictionary<long, PlayerData> _cache = new();
    private readonly object _lock = new();

    public AssetService(PlayerDataRepository repo, DataService data, ItemConfig items)
    {
        _repo = repo;
        _data = data;
        _items = items;
    }

    public ItemConfig Items => _items;

    /// <summary>当前在线的玩家数据（快照用）。</summary>
    public System.Collections.Generic.IEnumerable<PlayerData> SnapshotAll()
    {
        System.Collections.Generic.List<PlayerData> list;
        lock (_lock) { list = new System.Collections.Generic.List<PlayerData>(_cache.Values); }
        return list;
    }
    public DataService Data => _data;

    // ================================================================
    //  加载
    // ================================================================

    public PlayerData Get(long playerId)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(playerId, out var p)) return p;

            p = _repo.Load(playerId);
            if (p != null) _cache[playerId] = p;
            return p;
        }
    }

    /// <summary>下线：把内存数据推给 DataService 并移出缓存。</summary>
    public void Unload(long playerId)
    {
        PlayerData p;
        lock (_lock)
        {
            if (!_cache.TryGetValue(playerId, out p)) return;
            _cache.Remove(playerId);
        }

        SaveAll(p, urgent: true);
    }

    // ================================================================
    //  物品
    // ================================================================

    /// <summary>加物品（掉落/任务/购买都走它）。</summary>
    public int AddItem(long playerId, int tid, int num, string reason, string traceId)
    {
        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        lock (_lock)
        {
            if (!p.AddItem(tid, num, _items, out var added))
                return ErrorCode.BagFull;

            // urgent：物品必须立即落库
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

        lock (_lock)
        {
            if (!p.AddCoin(delta)) return ErrorCode.NotEnoughCoin;

            _data.Enqueue(DataChange.ForPlayer(p));
            _data.Enqueue(DataChange.ForLog(AssetLogEntry.Coin(traceId, playerId, delta, reason)));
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

    /// <summary>销毁物品。</summary>
    public int Destroy(long playerId, long instanceId, int num, string traceId)
    {
        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        lock (_lock)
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

    // ================================================================
    //  装备
    // ================================================================

    public int Equip(long playerId, long instanceId, string traceId)
    {
        var p = Get(playerId);
        if (p == null) return ErrorCode.PlayerNotFound;

        lock (_lock)
        {
            var before = p.Bag.Get(instanceId);
            if (before == null) return ErrorCode.ItemNotFound;
            int tid = before.Tid;

            if (!p.TryEquip(instanceId, _items, out int err)) return err;

            p.ApplyEquipStats(_items);
            _repo.SaveEquip(playerId, p.Equip);

            // 装备位变动 → 把涉及的实例都写一遍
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

        lock (_lock)
        {
            if (!p.Equip.TryGetValue((EquipSlot)slot, out var item)) return ErrorCode.ItemNotFound;
            int tid = item.Tid;

            if (!p.TryUnequip((EquipSlot)slot, out int err)) return err;

            p.ApplyEquipStats(_items);
            _repo.SaveEquip(playerId, p.Equip);

            _data.WriteUrgent(DataChange.ForItem(playerId, item));
            _data.Enqueue(DataChange.ForPlayer(p));

            _data.Enqueue(DataChange.ForLog(
                AssetLogEntry.Item(traceId, playerId, AssetOp.Unequip, item.Id, tid, 0, "unequip")));

            return ErrorCode.Ok;
        }
    }

    // ================================================================
    //  查询
    // ================================================================

    /// <summary>IAssetService 实现：按 playerId 取背包。</summary>
    public ResBackpack GetBackpack(long playerId)
    {
        var p = Get(playerId);
        if (p == null) return new ResBackpack { Code = ErrorCode.PlayerNotFound };

        var r = BuildBackpack(p);
        GetEquipSummary(playerId, out int atk, out int def, out int mhp);
        r.Code = atk * 1000 + def;   // 复用 Code 字段传装备加成太脏，见下面 GetEquipSummary
        r.Code = ErrorCode.Ok;
        return r;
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

        lock (_lock)
        {
            foreach (var it in p.Bag.All)
                list.Add(ToSlot(it, 0));

            foreach (var kv in p.Equip)
                list.Add(ToSlot(kv.Value, (byte)kv.Key));

            return new ResBackpack
            {
                Code = ErrorCode.Ok,
                Coin = p.Coin,
                Items = list.ToArray(),
                Capacity = p.Bag.Capacity,
            };
        }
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

    /// <summary>保存一个玩家的全部数据。</summary>
    public void SaveAll(PlayerData p, bool urgent)
    {
        if (p == null) return;

        foreach (var c in _repo.BuildChanges(p))
        {
            if (urgent) _data.WriteUrgent(c);
            else _data.Enqueue(c);
        }

        try { _repo.SaveEquip(p.PlayerId, p.Equip); }
        catch (Exception ex) { Log.Warn($"[asset] save equip failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var kv in _cache) SaveAll(kv.Value, urgent: true);
            _cache.Clear();
        }
    }
}
