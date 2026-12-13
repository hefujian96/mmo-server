using System;

namespace Mmo.Shared.Messages;

/// <summary>
/// <see cref="ResEntityStates"/> 的手写 protobuf 编码器（服务端专用）。
/// <para>
/// 为什么不用 protobuf-net：实测 1800 人时每个状态包（60~80 个实体）编码约 30µs，
/// 一帧 1800 个包就是 30ms，占场景帧 28%。手写写入器约 3~5µs，快 6~8 倍。
/// </para>
/// <para>
/// 帧内不能把编码搬到别的线程：状态包里的 <see cref="EntityState"/> 对象是跨周期复用的，
/// 延迟编码会读到下一帧被改写过的数据。所以这里是"同线程、更快地编码"。
/// </para>
/// <para>
/// 兼容性：按 proto3 语义跳过默认值字段，字段号/类型必须与
/// <see cref="EntityState"/> 上的 <c>[ProtoMember]</c> 完全一致；
/// SelfTest 里有"手写编码 → protobuf-net 解码"的往返断言。
/// </para>
/// </summary>
public static class StatePacketWriter
{
    // 字段 tag（field &lt;&lt; 3 | wireType），全部是 varint
    private const byte TagWorldId = 0x08;        // EntityState.1
    private const byte TagXcm = 0x10;            // EntityState.2
    private const byte TagZcm = 0x18;            // EntityState.3
    private const byte TagDir = 0x20;            // EntityState.4
    private const byte TagHp = 0x28;             // EntityState.5
    private const byte TagAiState = 0x30;        // EntityState.6
    private const byte TagTargetWorldId = 0x38;  // EntityState.7
    private const byte TagFlags = 0x40;          // EntityState.8

    private const byte TagStates = 0x0A;         // ResEntityStates.1 (repeated, wire 2)
    private const byte TagServerTick = 0x10;     // ResEntityStates.2 (uint, wire 0)

    /// <summary>
    /// 编码一个状态包。<paramref name="sizeBuf"/> 是复用的临时数组（场景线程独占）。
    /// </summary>
    public static byte[] Encode(EntityState[] states, uint serverTick, ref int[] sizeBuf)
        => Encode(states, states?.Length ?? 0, serverTick, ref sizeBuf);

    /// <summary>
    /// 编码前 <paramref name="count"/> 个元素（数组可以比 count 大，用于复用缓冲）。
    /// </summary>
    public static byte[] Encode(EntityState[] states, int count, uint serverTick, ref int[] sizeBuf)
    {
        int len = Measure(states, count, serverTick, ref sizeBuf);
        var dst = new byte[len];
        Encode(states, count, serverTick, ref sizeBuf, dst);
        return dst;
    }

    /// <summary>
    /// 先量出编码后的精确长度（写进调用方的复用缓冲），用于从池里租一个**恰好大小**的数组，
    /// 避免每包 `new byte[len]`（3000 人同屏时约 3 万次/秒、40MB/s）。
    /// </summary>
    public static int Measure(EntityState[] states, int count, uint serverTick, ref int[] sizeBuf)
    {
        if (states == null) { count = 0; }
        else if (count > states.Length) count = states.Length;

        if (sizeBuf == null || sizeBuf.Length < count)
            sizeBuf = new int[Math.Max(16, count)];

        int bodyLen = 0;
        for (int i = 0; i < count; i++)
        {
            int len = EntitySize(states[i]);
            sizeBuf[i] = len;
            bodyLen += 1 + VarintSize((uint)len) + len;
        }
        bodyLen += 1 + VarintSize(serverTick);   // ServerTick：tag + varint
        return bodyLen;
    }

    /// <summary>
    /// 编码进调用方提供的缓冲（长度必须等于 <see cref="Measure"/> 的结果）。
    /// 返回实际写入长度；缓冲长度不匹配返回 -1。
    /// <para>内部会再量一次，适合"不信任调用方 sizeBuf"的场景；热路径请用 <see cref="Write"/>。</para>
    /// </summary>
    public static int Encode(EntityState[] states, int count, uint serverTick, ref int[] sizeBuf, byte[] dst)
    {
        int expected = Measure(states, count, serverTick, ref sizeBuf);
        if (dst == null || dst.Length != expected) return -1;
        return Write(states, count, serverTick, ref sizeBuf, dst);
    }

    /// <summary>
    /// 热路径：调用方**必须先调用 <see cref="Measure"/>**（<paramref name="sizeBuf"/> 已填好），
    /// 这里只做一遍写入，避免同一次编码量三遍长度。
    /// </summary>
    public static int Write(EntityState[] states, int count, uint serverTick, ref int[] sizeBuf, byte[] dst)
    {
        if (states == null) count = 0;
        else if (count > states.Length) count = states.Length;

        int pos = 0;

        for (int i = 0; i < count; i++)
        {
            dst[pos++] = TagStates;
            pos = WriteVarint(dst, pos, (ulong)sizeBuf[i]);
            pos = WriteEntity(dst, pos, states[i]);
        }

        dst[pos++] = TagServerTick;
        pos = WriteVarint(dst, pos, serverTick);

        return pos;
    }

    private static int EntitySize(EntityState s)
    {
        int n = 0;
        if (s.WorldId != 0) n += 1 + VarintSize64((ulong)s.WorldId);
        if (s.Xcm != 0) n += 1 + VarintSize(ZigZag(s.Xcm));
        if (s.Zcm != 0) n += 1 + VarintSize(ZigZag(s.Zcm));
        if (s.Dir != 0) n += 1 + VarintSize(ZigZag(s.Dir));   // zigzag：负数只占 1~2 字节
        if (s.Hp != 0) n += 1 + VarintSize64((ulong)s.Hp);
        if (s.AiState != 0) n += 1 + VarintSize(s.AiState);
        if (s.TargetWorldId != 0) n += 1 + VarintSize64((ulong)s.TargetWorldId);
        if (s.Flags != 0) n += 1 + VarintSize(s.Flags);
        return n;
    }

    private static int WriteEntity(byte[] dst, int pos, EntityState s)
    {
        if (s.WorldId != 0)
        {
            dst[pos++] = TagWorldId;
            pos = WriteVarint(dst, pos, (ulong)s.WorldId);
        }

        if (s.Xcm != 0)
        {
            dst[pos++] = TagXcm;
            pos = WriteVarint(dst, pos, ZigZag(s.Xcm));
        }

        if (s.Zcm != 0)
        {
            dst[pos++] = TagZcm;
            pos = WriteVarint(dst, pos, ZigZag(s.Zcm));
        }

        if (s.Dir != 0)
        {
            dst[pos++] = TagDir;
            pos = WriteVarint(dst, pos, ZigZag(s.Dir));
        }

        if (s.Hp != 0)
        {
            dst[pos++] = TagHp;
            pos = WriteVarint(dst, pos, (ulong)s.Hp);
        }

        if (s.AiState != 0)
        {
            dst[pos++] = TagAiState;
            pos = WriteVarint(dst, pos, s.AiState);
        }

        if (s.TargetWorldId != 0)
        {
            dst[pos++] = TagTargetWorldId;
            pos = WriteVarint(dst, pos, (ulong)s.TargetWorldId);
        }

        if (s.Flags != 0)
        {
            dst[pos++] = TagFlags;
            pos = WriteVarint(dst, pos, s.Flags);
        }

        return pos;
    }

    /// <summary>zigzag：-1→1、1→2、-6789→13577，负数不再符号扩展到 10 字节。</summary>
    private static uint ZigZag(int v) => (uint)((v << 1) ^ (v >> 31));

    private static int WriteVarint(byte[] dst, int pos, ulong value)
    {
        while (value >= 0x80)
        {
            dst[pos++] = (byte)(value | 0x80);
            value >>= 7;
        }
        dst[pos++] = (byte)value;
        return pos;
    }

    /// <summary>无符号 64 位的 varint 字节数。</summary>
    private static int VarintSize64(ulong value)
    {
        int n = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            n++;
        }
        return n;
    }

    private static int VarintSize(uint value) => VarintSize64(value);
}
