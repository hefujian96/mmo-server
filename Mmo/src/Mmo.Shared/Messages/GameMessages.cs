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

    // ---- M2：掉落物用 ----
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
