using System;
using System.Threading;

namespace Mmo.Game.Items;

/// <summary>
/// 物品实例。**从 M1 就按实例存**，避免后面加强化/词条时全表迁移。
/// </summary>
public sealed class ItemInstance
{
    public long Id;
    public int Tid;
    public int Num = 1;
    public int Strengthen;
    public bool Bound;
    public byte[] Affixes;

    public ItemInstance Clone() => new()
    {
        Id = Id,
        Tid = Tid,
        Num = Num,
        Strengthen = Strengthen,
        Bound = Bound,
        Affixes = Affixes == null ? null : (byte[])Affixes.Clone(),
    };
}

/// <summary>
/// 物品 id 生成器：<c>[41 位秒][8 位机器][14 位序列]</c>。
/// <para>
/// 不用数据库自增的原因：打怪掉落、拍卖上架时东西还没落库，需要立刻拿到全局唯一 id。
/// </para>
/// </summary>
public static class ItemIdGen
{
    private const int MachineBits = 8;
    private const int SeqBits = 14;
    private const long SeqMask = (1L << SeqBits) - 1;
    private const long MachineMask = (1L << MachineBits) - 1;

    /// <summary>2025-01-01 00:00:00 UTC，作为时间起点。</summary>
    /// <remarks>机器 8 位（256 台），序列 14 位（单机每秒 16384 个）。</remarks>
    private const long Epoch = 1_735_689_600;

    private static int _machineId;
    private static int _seq;

    public static int MachineId => _machineId;

    public static void Configure(int machineId)
    {
        _machineId = machineId & (int)MachineMask;
    }

    public static long Next()
    {
        long sec = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Epoch;
        int seq = (int)(Interlocked.Increment(ref _seq) & SeqMask);
        return (sec << (MachineBits + SeqBits))
             | ((long)(_machineId & (int)MachineMask) << SeqBits)
             | (long)seq;
    }

    /// <summary>把 id 拆回 (秒, 机器, 序列)，用于排查。</summary>
    public static (long sec, int machine, int seq) Parse(long id)
    {
        long seq = id & SeqMask;
        int machine = (int)((id >> SeqBits) & MachineMask);
        long sec = id >> (MachineBits + SeqBits);
        return (sec, machine, (int)seq);
    }
}
