using System;
using System.Collections.Generic;

namespace Mmo.Game.Items;

/// <summary>
/// 背包：**实例列表**，不是 <c>tid → num</c>。
/// <para>
/// 为什么必须是实例：一旦要做强化、词条、绑定，<c>tid → num</c> 就得推倒重来。
/// </para>
/// <para>
/// **只在 Base 分片内串行访问**（M3 阶段 Base 还是单进程但由同一个邮箱串行化），
/// 所以内部不加锁；跨进程不共享内存。
/// </para>
/// </summary>
public sealed class Backpack
{
    public const int DefaultCapacity = 200;

    public int Capacity = DefaultCapacity;

    private readonly Dictionary<long, ItemInstance> _items = new();
    private readonly Dictionary<int, List<long>> _byTid = new();

    public int Count => _items.Count;
    public bool IsFull => _items.Count >= Capacity;
    public IEnumerable<ItemInstance> All => _items.Values;

    public ItemInstance Get(long instanceId)
        => _items.TryGetValue(instanceId, out var v) ? v : null;

    public bool Has(long instanceId) => _items.ContainsKey(instanceId);

    /// <summary>
    /// 放入物品。先尝试堆叠，放不下就占新格子。
    /// </summary>
    /// <param name="item">会被修改（堆叠后 Num 可能变 0）。成功时回填真实 instanceId。</param>
    public bool TryAdd(ItemInstance item, ItemConfig cfg, out long instanceId)
    {
        instanceId = 0;
        if (item == null || item.Num <= 0) return false;

        if (item.Id == 0) item.Id = ItemIdGen.Next();

        // ① 堆叠
        if (TryStack(item, cfg))
        {
            instanceId = item.Id;
            return true;
        }

        // ② 新格子
        if (IsFull) return false;

        _items[item.Id] = item;
        Index(item);
        instanceId = item.Id;
        return true;
    }

    private bool TryStack(ItemInstance item, ItemConfig cfg)
    {
        int maxStack = cfg?.MaxStackOf(item.Tid) ?? 1;
        if (maxStack <= 1) return false;
        if (!_byTid.TryGetValue(item.Tid, out var ids)) return false;

        for (int i = 0; i < ids.Count; i++)
        {
            var exist = _items[ids[i]];
            if (!CanStack(exist, item)) continue;

            int room = maxStack - exist.Num;
            if (room <= 0) continue;

            int move = Math.Min(room, item.Num);
            exist.Num += move;
            item.Num -= move;

            if (item.Num <= 0) return true;
        }

        return false;
    }

    /// <summary>同 tid + 同强化 + 同绑定 + 同词条才能叠。</summary>
    private static bool CanStack(ItemInstance a, ItemInstance b)
        => a.Tid == b.Tid && a.Strengthen == b.Strengthen
           && a.Bound == b.Bound && SameAffixes(a, b);

    private static bool SameAffixes(ItemInstance a, ItemInstance b)
    {
        if (a.Affixes == null && b.Affixes == null) return true;
        if (a.Affixes == null || b.Affixes == null) return false;
        if (a.Affixes.Length != b.Affixes.Length) return false;

        for (int i = 0; i < a.Affixes.Length; i++)
            if (a.Affixes[i] != b.Affixes[i]) return false;

        return true;
    }

    /// <summary>
    /// 扣除数量。数量不足返回 false（**不允许扣成负数**）。
    /// </summary>
    public bool TryConsume(long instanceId, int num, out ItemInstance item)
    {
        item = null;
        if (num <= 0) return false;
        if (!_items.TryGetValue(instanceId, out var exist)) return false;
        if (exist.Num < num) return false;

        exist.Num -= num;

        if (exist.Num == 0)
        {
            _items.Remove(instanceId);
            Unindex(exist);
        }

        item = exist;
        return true;
    }

    public ItemInstance RemoveAll(long instanceId)
    {
        if (!_items.TryGetValue(instanceId, out var exist)) return null;
        _items.Remove(instanceId);
        Unindex(exist);
        return exist;
    }

    public void Clear()
    {
        _items.Clear();
        _byTid.Clear();
    }

    /// <summary>从存档恢复（不经过堆叠逻辑，直接放）。</summary>
    public void Restore(ItemInstance item)
    {
        if (item == null || item.Id == 0) return;
        _items[item.Id] = item;
        Index(item);
    }

    private void Index(ItemInstance item)
    {
        if (!_byTid.TryGetValue(item.Tid, out var list))
        {
            list = new List<long>();
            _byTid[item.Tid] = list;
        }
        list.Add(item.Id);
    }

    private void Unindex(ItemInstance item)
    {
        if (!_byTid.TryGetValue(item.Tid, out var list)) return;
        list.Remove(item.Id);
        if (list.Count == 0) _byTid.Remove(item.Tid);
    }

    /// <summary>统计某 tid 的总数量（任务/消耗品检查用）。</summary>
    public int CountOf(int tid)
    {
        if (!_byTid.TryGetValue(tid, out var ids)) return 0;
        int sum = 0;
        for (int i = 0; i < ids.Count; i++) sum += _items[ids[i]].Num;
        return sum;
    }
}
