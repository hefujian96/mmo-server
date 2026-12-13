using System;
using System.Threading;

namespace Mmo.Game.Items;

/// <summary>
/// 物品实例。**按实例存**，避免后面加强化/词条时全表迁移。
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
/// Base 按逻辑秒批量预留编号，未使用的编号允许跳过。高位用于排查分配批次，不作为物品创建时间。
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

    private static Sequence _sequence = new(0);
    public static int MachineId => _sequence.Machine;
    public static void Configure(int machineId, Func<long, long> reserve = null)
        => Volatile.Write(ref _sequence, new Sequence(machineId, reserve));
    public static long Next() => Volatile.Read(ref _sequence).Next();

    public sealed class Sequence
    {
        private sealed class Block
        {
            public readonly long Second;
            public int Offset = -1;
            public Block(long second) => Second = second;
        }

        public int Machine { get; }
        private readonly Func<long, long> _reserve;
        private readonly object _gate = new();
        private Block _current;

        public Sequence(int machine, Func<long, long> reserve = null)
        {
            if (machine < 0 || machine > MachineMask) throw new ArgumentOutOfRangeException(nameof(machine));
            Machine = machine;
            _reserve = reserve;
            _current = Allocate(0);
        }

        private Block Allocate(long floor)
        {
            long min = Math.Max(floor, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Epoch);
            long second = _reserve?.Invoke(min) ?? min;
            if (second < min || second >= (1L << 41)) throw new InvalidOperationException("Invalid item ID block");
            return new Block(second);
        }

        public long Next()
        {
            while (true)
            {
                var block = Volatile.Read(ref _current);
                int seq = Interlocked.Increment(ref block.Offset);
                if ((uint)seq <= SeqMask)
                    return (block.Second << (MachineBits + SeqBits)) | ((long)Machine << SeqBits) | (uint)seq;

                // 每个线程只消费自己取得的号段。旧段用完时只允许一个线程换段。
                lock (_gate)
                    if (_current == block) Volatile.Write(ref _current, Allocate(block.Second + 1));
            }
        }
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
