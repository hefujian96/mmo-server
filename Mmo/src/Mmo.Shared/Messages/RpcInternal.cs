using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

// ============================ 进程间内部消息 ============================

/// <summary>通用应答（内部 RPC 用，不带业务字段）。</summary>
[ProtoContract]
public sealed class RpcAck : IMessage
{
    [ProtoMember(3)] public long InstanceId { get; set; }
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public string Message { get; set; } = "";
}

/// <summary>取空间快照（网关 → Base）。</summary>
[ProtoContract]
public sealed class RpcSpatialReq : IMessage
{
    [ProtoMember(1)] public int MapId { get; set; }
}

[ProtoContract]
public sealed class RpcSpatialResp : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long PlayerId { get; set; }
    [ProtoMember(3)] public long AccountId { get; set; }
    [ProtoMember(4)] public string Name { get; set; }
    [ProtoMember(5)] public int Level { get; set; }
    [ProtoMember(6)] public int Hp { get; set; }
    [ProtoMember(7)] public int MaxHp { get; set; }
    [ProtoMember(8)] public int Mp { get; set; }
    [ProtoMember(9)] public int MaxMp { get; set; }
    [ProtoMember(10)] public int MapId { get; set; }
    [ProtoMember(11)] public float X { get; set; }
    [ProtoMember(12)] public float Z { get; set; }
}

/// <summary>存位置（场景 → Base）。</summary>
[ProtoContract]
public sealed class RpcSavePosReq : IMessage
{
    [ProtoMember(1)] public int MapId { get; set; }
    [ProtoMember(2)] public float X { get; set; }
    [ProtoMember(3)] public float Z { get; set; }
}

/// <summary>加物品 / 加钱 / 加经验（场景/交易 → Base）。</summary>
[ProtoContract]
public sealed class RpcAddItemReq : IMessage
{
    [ProtoMember(1)] public int Tid { get; set; }
    [ProtoMember(2)] public int Num { get; set; }
    [ProtoMember(3)] public long InstanceId { get; set; }
    [ProtoMember(4)] public string Reason { get; set; } = "";
}

[ProtoContract]
public sealed class RpcAddCoinReq : IMessage
{
    [ProtoMember(1)] public long Delta { get; set; }
    [ProtoMember(2)] public string Reason { get; set; } = "";
}

[ProtoContract]
public sealed class RpcGainExpReq : IMessage
{
    [ProtoMember(1)] public long Exp { get; set; }
    [ProtoMember(2)] public int Level { get; set; }
}

/// <summary>下线（网关 → Base）。</summary>
[ProtoContract]
public sealed class RpcOfflineReq : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
}
/// <summary>托管请求（Trade → Base）。</summary>
[ProtoContract]
public sealed class RpcEscrowReq : IMessage
{
    [ProtoMember(1)] public long InstanceId { get; set; }
    [ProtoMember(2)] public int Num { get; set; }
}

[ProtoContract]
public sealed class RpcEscrowResp : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public int Tid { get; set; }
    [ProtoMember(3)] public int Num { get; set; }
}
