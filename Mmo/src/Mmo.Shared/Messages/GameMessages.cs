using System;
using ProtoBuf;

namespace Mmo.Shared.Messages;

/// <summary>角色摘要，用于选角列表。</summary>
[ProtoContract]
public sealed class PlayerBrief
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public string Name { get; set; }
    [ProtoMember(3)] public int Level { get; set; }
    [ProtoMember(4)] public int Job { get; set; }
    [ProtoMember(5)] public int MapId { get; set; }
}

/// <summary>视野内一个实体的完整信息（首帧与进入视野时用）。</summary>
[ProtoContract]
public sealed class EntityView
{
    [ProtoMember(1)] public long WorldId { get; set; }
    [ProtoMember(2)] public long PlayerId { get; set; }
    [ProtoMember(3)] public string Name { get; set; }
    [ProtoMember(4)] public byte Kind { get; set; }
    [ProtoMember(5)] public float X { get; set; }
    [ProtoMember(6)] public float Z { get; set; }
    [ProtoMember(7)] public float Dir { get; set; }
    [ProtoMember(8)] public int Hp { get; set; }
    [ProtoMember(9)] public int MaxHp { get; set; }
    [ProtoMember(10)] public int Level { get; set; }

    // ---- 掉落物 ----
    [ProtoMember(11)] public int Tid { get; set; }
    [ProtoMember(12)] public int Num { get; set; }
    [ProtoMember(13)] public long OwnerPlayerId { get; set; }
}

// ============================ Player ============================

[ProtoContract]
public sealed class ReqPlayerList : Protocol.IMessage
{
}

[ProtoContract]
public sealed class ResPlayerList : Protocol.IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public PlayerBrief[] Players { get; set; }
}

[ProtoContract]
public sealed class ReqSelectPlayer : Protocol.IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
}

[ProtoContract]
public sealed class ResSelectPlayer : Protocol.IMessage
{
    // 仅 Base 到网关使用，网关重建客户端响应时不转发。
    [ProtoMember(7)] public long SessionEpoch { get; set; }
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public PlayerBrief Player { get; set; }
    [ProtoMember(3)] public int Hp { get; set; }
    [ProtoMember(4)] public int MaxHp { get; set; }
    [ProtoMember(5)] public int Mp { get; set; }
    [ProtoMember(6)] public int MaxMp { get; set; }
}

[ProtoContract]
public sealed class ReqEnterScene : Protocol.IMessage
{
    [ProtoMember(1)] public int MapId { get; set; }
}

[ProtoContract]
public sealed class ResEnterScene : Protocol.IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long WorldId { get; set; }
    [ProtoMember(3)] public int SceneId { get; set; }
    [ProtoMember(4)] public float X { get; set; }
    [ProtoMember(5)] public float Z { get; set; }
}

[ProtoContract]
public sealed class ResPlayerVitals : Protocol.IMessage
{
    [ProtoMember(1)] public int Hp { get; set; }
    [ProtoMember(2)] public int MaxHp { get; set; }
    [ProtoMember(3)] public int Mp { get; set; }
    [ProtoMember(4)] public int MaxMp { get; set; }
}

// ============================ Scene ============================

[ProtoContract]
public sealed class ReqMoveTo : Protocol.IMessage
{
    [ProtoMember(1)] public float X { get; set; }
    [ProtoMember(2)] public float Z { get; set; }
}

[ProtoContract]
public sealed class ResMoveTo : Protocol.IMessage
{
    [ProtoMember(1)] public long WorldId { get; set; }
    [ProtoMember(2)] public float X { get; set; }
    [ProtoMember(3)] public float Z { get; set; }
}

[ProtoContract]
public sealed class ResSyncStatus : Protocol.IMessage
{
    [ProtoMember(1)] public long WorldId { get; set; }
    [ProtoMember(2)] public float X { get; set; }
    [ProtoMember(3)] public float Z { get; set; }
    [ProtoMember(4)] public float Dir { get; set; }
    [ProtoMember(5)] public byte Status { get; set; }
}

[ProtoContract]
public sealed class ResEnterAOI : Protocol.IMessage
{
    [ProtoMember(1)] public EntityView[] Entities { get; set; }
}

[ProtoContract]
public sealed class ResLeaveAOI : Protocol.IMessage
{
    [ProtoMember(1)] public long[] WorldIds { get; set; }
}

[ProtoContract]
public sealed class ResEntityEnter : Protocol.IMessage
{
    [ProtoMember(1)] public EntityView Entity { get; set; }
}

[ProtoContract]
public sealed class ResEntityLeave : Protocol.IMessage
{
    [ProtoMember(1)] public long WorldId { get; set; }
}

/// <summary>实体状态包里的标志位。</summary>
[Flags]
public enum EntityStateFlags : byte
{
    None = 0,
    Moved = 1,
    Hp = 2,
    Ai = 4,
    Target = 8,
}

/// <summary>一个实体的绝对状态（聚合包里的最小单元）。</summary>
[ProtoContract]
public sealed class EntityState
{
    [ProtoMember(1)] public long WorldId;

    /// <summary>厘米，避免浮点传输。ZigZag：负坐标只占 2~3 字节（普通 int32 要 10 字节）。</summary>
    [ProtoMember(2, DataFormat = DataFormat.ZigZag)] public int Xcm;
    [ProtoMember(3, DataFormat = DataFormat.ZigZag)] public int Zcm;

    /// <summary>0.01 弧度（-314~314）。zigzag int32：负数不再占 10 字节。</summary>
    [ProtoMember(4, DataFormat = DataFormat.ZigZag)] public int Dir;

    [ProtoMember(5)] public int Hp;
    [ProtoMember(6)] public byte AiState;
    [ProtoMember(7)] public long TargetWorldId;
    [ProtoMember(8)] public byte Flags;

    /// <summary>上次被 Stage 的时间（TickCount64），仅服务端用于 outbox TTL，不上线。</summary>
    public long LastTouchedMs;
}

/// <summary>
/// 按玩家聚合的状态包：一个玩家一个包，里面装这一周期内他视野里所有变化。
/// <para>
/// 条数从 O(实体×观察者) 降到 O(玩家)；坐标用绝对值，丢包后下一包自愈。
/// </para>
/// </summary>
[ProtoContract]
public sealed class ResEntityStates : Protocol.IMessage
{
    [ProtoMember(1)] public EntityState[] States { get; set; }
    [ProtoMember(2)] public uint ServerTick { get; set; }
}
