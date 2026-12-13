using System;
using System.Collections.Generic;
using Mmo.Shared.Common;

namespace Mmo.Game.Items;

/// <summary>
/// 玩家**长期数据**（Base 侧）：背包、装备、金币、等级。
/// <para>
/// 和 <c>PlayerEntity</c>（空间态）严格分开：
/// Base 不关心坐标之外的世界，Cell 不关心背包。
/// </para>
/// </summary>
public sealed class PlayerData
{
    public long PlayerId;
    public long AccountId;
    public string Name = "";

    public int Job = 1;
    public int Level = 1;
    public long Exp;

    public int Hp;
    public int MaxHp = 100;
    public int Mp;
    public int MaxMp = 50;

    public long Coin;

    public int MapId = 1;
    public float X;
    public float Z;

    public Backpack Bag { get; private set; } = new();
    public Dictionary<EquipSlot, ItemInstance> Equip { get; private set; } = new();

    // 每个已裁决的命令推进一次，与内存中的 Touch 次数无关。
    public long AssetVersion;

    /// <summary>仅限修改金币、经验、版本等值字段。背包和装备共享，草稿必须视其为只读。</summary>
    public PlayerData CloneForScalarChange() => (PlayerData)MemberwiseClone();

    public PlayerData CloneForAssets()
    {
        var copy = (PlayerData)MemberwiseClone();
        copy.Bag = new Backpack { Capacity = Bag.Capacity };
        foreach (var item in Bag.All) copy.Bag.Restore(item.Clone());
        copy.Equip = new();
        foreach (var pair in Equip) copy.Equip.Add(pair.Key, pair.Value.Clone());
        return copy;
    }

    /// <summary>版本号：每次变更 +1，用于 DataService 幂等。</summary>
    public long Version;

    public void Touch() => Version++;

    // ================================================================
    //  装备
    // ================================================================

    public bool TryEquip(long instanceId, ItemConfig cfg, out int error)
    {
        error = 0;

        var item = Bag.Get(instanceId);
        if (item == null) { error = ErrorCode.ItemNotFound; return false; }

        var def = cfg?.Get(item.Tid);
        if (def == null || def.Type != ItemType.Equip || def.Slot == EquipSlot.None)
        {
            error = ErrorCode.CannotEquip;
            return false;
        }

        if (Level < def.ReqLevel) { error = ErrorCode.CannotEquip; return false; }

        // 先把当前位置的装备脱下来
        if (Equip.TryGetValue(def.Slot, out var old))
        {
            Equip.Remove(def.Slot);
            Bag.Restore(old);
        }

        Bag.RemoveAll(instanceId);
        Equip[def.Slot] = item;
        Touch();
        return true;
    }

    public bool TryUnequip(EquipSlot slot, out int error)
    {
        error = 0;
        if (!Equip.TryGetValue(slot, out var item)) { error = ErrorCode.ItemNotFound; return false; }
        if (Bag.IsFull) { error = ErrorCode.BagFull; return false; }

        Equip.Remove(slot);
        Bag.Restore(item);
        Touch();
        return true;
    }

    public void ApplyEquipStats(ItemConfig cfg)
    {
        int atk = 0, def = 0, hp = 0;

        foreach (var kv in Equip)
        {
            var d = cfg?.Get(kv.Value.Tid);
            if (d == null) continue;

            // 强化加成：每级 +2 攻 / +1 防 / +10 血（P0 规则，配置化留给后面）
            int s = kv.Value.Strengthen;

            atk += d.Attack + s * 2;
            def += d.Defense + s * 1;
            hp += d.Hp + s * 10;
        }

        EquipAttack = atk;
        EquipDefense = def;
        EquipHp = hp;
    }

    public int EquipAttack { get; private set; }
    public int EquipDefense { get; private set; }
    public int EquipHp { get; private set; }

    // ================================================================
    //  资产
    // ================================================================

    public bool AddCoin(long delta)
    {
        if (delta == 0) return true;
        if (delta < -Coin || delta > long.MaxValue - Coin) return false;
        Coin += delta;
        Touch();
        return true;
    }

    /// <summary>加物品。满包返回 false。</summary>
    public bool AddItem(int tid, int num, ItemConfig cfg, out ItemInstance added, List<ItemInstance> changed = null)
    {
        added = null;
        if (tid <= 0 || num <= 0) return false;

        var inst = new ItemInstance
        {
            Id = ItemIdGen.Next(),
            Tid = tid,
            Num = num,
            Bound = cfg?.Get(tid)?.BindOnPickup ?? false,
        };

        if (!Bag.TryAdd(inst, cfg, out long realId, changed)) return false;

        added = Bag.Get(realId);
        Touch();
        return true;
    }

    /// <summary>扣物品（按 instanceId）。</summary>
    public bool ConsumeItem(long instanceId, int num)
    {
        if (!Bag.TryConsume(instanceId, num, out _)) return false;
        Touch();
        return true;
    }
}
