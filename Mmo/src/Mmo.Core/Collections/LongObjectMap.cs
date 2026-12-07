using System;

namespace Mmo.Core.Collections;

/// <summary>
/// 键为正 long、值为引用类型的开放寻址哈希表（线性探测）。
/// <para>
/// 用途：每个玩家一份的 AOI 状态表（~100~300 条）。`Dictionary&lt;long,T&gt;` 每次查找要跳
/// 桶数组 + 条目数组两处内存；这里 keys/values 两个连续数组，单次探测更省缓存。
/// 在 18 万~70 万次/秒的 <c>StageMove</c> 热路径上差别明显。
/// </para>
/// <para>
/// 约束：key 必须是 **正数**（0 表示空槽，-1 表示删除墓碑），WorldId 从 1000001 起，满足。
/// 删除是惰性墓碑，迭代时跳过；容量在负载因子超阈值时翻倍并重排（墓碑会被清掉）。
/// </para>
/// </summary>
public sealed class LongObjectMap<T> where T : class
{
    private const long Empty = 0;
    private const long Tombstone = -1;

    private long[] _keys;
    private T[] _values;
    private int _count;

    /// <summary>已占用的槽位数（活条目 + 墓碑）。墓碑必须计入负载：否则删多之后探测链会退化成长链表。</summary>
    private int _used;

    private int _mask;

    public LongObjectMap(int capacity = 128)
    {
        capacity = RoundUpPow2(Math.Max(16, capacity));
        _keys = new long[capacity];
        _values = new T[capacity];
        _mask = capacity - 1;
    }

    public int Count => _count;

    /// <summary>槽位总数（含空槽与墓碑），配合 <see cref="TryGetSlot"/> 做无分配遍历。</summary>
    public int SlotCount => _keys.Length;

    public int Capacity => _keys.Length;

    public bool TryGetValue(long key, out T value)
    {
        int i = Hash(key) & _mask;
        int probes = 0;

        while (true)
        {
            long k = _keys[i];
            if (k == key)
            {
                value = _values[i];
                return true;
            }

            if (k == Empty) { value = null; return false; }

            i = (i + 1) & _mask;
            if (++probes > _keys.Length) { value = null; return false; }   // 理论上不会发生
        }
    }

    /// <summary>不存在则新增；返回对应的值对象（等价于 GetOrAdd）。</summary>
    public T GetOrAdd(long key, Func<T> factory)
    {
        if (TryGetValue(key, out var existing)) return existing;

        EnsureRoom();
        AddInternal(key, factory());
        return _values[FindSlot(key)];
    }

    public void Set(long key, T value)
    {
        EnsureRoom();

        int i = FindSlotForInsert(key, out bool exists);
        if (!exists) _count++;
        if (_keys[i] == Empty) _used++;     // 复用墓碑槽不算新增占用（它已经在 _used 里）
        _keys[i] = key;
        _values[i] = value;
    }

    /// <summary>
    /// 容量检查：负载（含墓碑）到 70% 就重排。
    /// 如果墓碑比活条目还多，直接原地压缩；否则翻倍扩容。
    /// </summary>
    private void EnsureRoom()
    {
        if ((long)(_used + 1) * 10 < (long)_keys.Length * 7) return;

        if ((long)_count * 2 < _keys.Length)
            Rehash(_keys.Length);       // 墓碑太多：同容量重排（压缩）
        else
            Rehash(_keys.Length << 1);  // 真的满了：扩容
    }

    public bool Remove(long key)
    {
        int i = Hash(key) & _mask;
        int probes = 0;

        while (true)
        {
            long k = _keys[i];
            if (k == key)
            {
                _keys[i] = Tombstone;
                _values[i] = null;
                _count--;
                return true;
            }

            if (k == Empty) return false;

            i = (i + 1) & _mask;
            if (++probes > _keys.Length) return false;
        }
    }

    public void Clear()
    {
        Array.Clear(_keys, 0, _keys.Length);
        Array.Clear(_values, 0, _values.Length);
        _count = 0;
        _used = 0;
    }

    /// <summary>无分配遍历：i 从 0 到 <see cref="SlotCount"/>-1。</summary>
    public bool TryGetSlot(int index, out long key, out T value)
    {
        long k = _keys[index];
        if (k == Empty || k == Tombstone)
        {
            key = 0;
            value = null;
            return false;
        }

        key = k;
        value = _values[index];
        return true;
    }

    // ---------------------------------------------------------------- 内部

    private void AddInternal(long key, T value)
    {
        int i = FindSlotForInsert(key, out bool exists);
        if (!exists) _count++;
        if (_keys[i] == Empty) _used++;     // 复用墓碑槽不算新增占用
        _keys[i] = key;
        _values[i] = value;
    }

    private int FindSlot(long key)
    {
        int i = Hash(key) & _mask;
        while (_keys[i] != key) i = (i + 1) & _mask;
        return i;
    }

    /// <summary>找到一个可写入的槽位（空槽复用第一个墓碑）；exists 表示同 key 已存在。</summary>
    private int FindSlotForInsert(long key, out bool exists)
    {
        int i = Hash(key) & _mask;
        int firstTombstone = -1;
        int probes = 0;

        while (true)
        {
            long k = _keys[i];

            if (k == key)
            {
                exists = true;
                return i;
            }

            if (k == Tombstone)
            {
                if (firstTombstone < 0) firstTombstone = i;
            }
            else if (k == Empty)
            {
                exists = false;
                return firstTombstone >= 0 ? firstTombstone : i;
            }

            i = (i + 1) & _mask;
            if (++probes > _keys.Length) { exists = false; return i; }
        }
    }

    /// <summary>按给定容量重建（同容量即"压缩墓碑"，翻倍即"扩容"）。</summary>
    private void Rehash(int capacity)
    {
        var oldKeys = _keys;
        var oldValues = _values;

        _keys = new long[capacity];
        _values = new T[capacity];
        _mask = capacity - 1;
        _count = 0;
        _used = 0;

        for (int i = 0; i < oldKeys.Length; i++)
        {
            long k = oldKeys[i];
            if (k == Empty || k == Tombstone) continue;
            AddInternal(k, oldValues[i]);
        }
    }

    private static int RoundUpPow2(int v)
    {
        int p = 16;
        while (p < v) p <<= 1;
        return p;
    }

    private static int Hash(long key)
    {
        // splitmix64 的低位混合：WorldId 是连续分配的，直接取低位会扎堆
        ulong x = (ulong)key;
        x ^= x >> 33;
        x *= 0xff51afd7ed558ccdUL;
        x ^= x >> 33;
        x *= 0xc4ceb9fe1a85ec53UL;
        x ^= x >> 33;
        return (int)x;
    }
}
