using System;
using System.Buffers.Binary;

namespace Mmo.Shared.Protocol;

/// <summary>帧通道。M1 只有 Reliable，字段保留以便后续拆双通道。</summary>
public enum Channel : byte
{
    Reliable = 0,
    Realtime = 1,
}

[Flags]
public enum FrameFlags : byte
{
    None = 0,
    Compressed = 1,
    Encrypted = 2,
}

/// <summary>
/// 16 字节帧头。
/// <code>
/// [0..3]   Length   uint32  含头总长（小端）
/// [4..7]   MsgId    uint32  (module &lt;&lt; 16) | cmd
/// [8..9]   Seq      uint16  请求序号，0 = 通知
/// [10..11] Version  uint16  协议版本
/// [12]     Channel  uint8   0=可靠 1=实时
/// [13]     Flags    uint8   压缩/加密
/// [14..15] Reserved uint16  预留
/// </code>
/// </summary>
public readonly struct FrameHeader
{
    public const int Size = 16;
    public const ushort CurrentVersion = 1;
    public const int MaxFrameLength = 64 * 1024;

    public readonly uint Length;
    public readonly uint MsgId;
    public readonly ushort Seq;
    public readonly ushort Version;
    public readonly byte Channel;
    public readonly byte Flags;
    public readonly ushort Reserved;

    public FrameHeader(uint length, uint msgId, ushort seq, ushort version,
                       byte channel, byte flags, ushort reserved)
    {
        Length = length;
        MsgId = msgId;
        Seq = seq;
        Version = version;
        Channel = channel;
        Flags = flags;
        Reserved = reserved;
    }

    public int PayloadLength => (int)Length - Size;

    public void WriteTo(Span<byte> dst)
    {
        if (dst.Length < Size) throw new ArgumentException("缓冲不足 16 字节", nameof(dst));
        BinaryPrimitives.WriteUInt32LittleEndian(dst[0..], Length);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[4..], MsgId);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[8..], Seq);
        BinaryPrimitives.WriteUInt16LittleEndian(dst[10..], Version);
        dst[12] = Channel;
        dst[13] = Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[14..], Reserved);
    }

    /// <summary>尝试从缓冲区头部读出一个完整帧头。</summary>
    public static bool TryRead(ReadOnlySpan<byte> src, out FrameHeader header)
    {
        header = default;
        if (src.Length < Size) return false;

        uint len = BinaryPrimitives.ReadUInt32LittleEndian(src[0..]);
        if (len < Size || len > MaxFrameLength) return false;

        header = new FrameHeader(
            len,
            BinaryPrimitives.ReadUInt32LittleEndian(src[4..]),
            BinaryPrimitives.ReadUInt16LittleEndian(src[8..]),
            BinaryPrimitives.ReadUInt16LittleEndian(src[10..]),
            src[12],
            src[13],
            BinaryPrimitives.ReadUInt16LittleEndian(src[14..]));
        return true;
    }

    public override string ToString()
        => $"len={Length} msg=0x{MsgId:X8} seq={Seq} v={Version} ch={Channel}";
}

/// <summary>所有协议消息的标记接口。</summary>
public interface IMessage
{
}
