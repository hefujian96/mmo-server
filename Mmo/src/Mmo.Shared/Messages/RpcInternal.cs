using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

/// <summary>Life 从服务端配置解析解锁券，客户端只能选择条目。</summary>
[ProtoContract]
public sealed class RpcRedeemTicket : IMessage
{
    [ProtoMember(1)] public int Kind { get; set; }
    [ProtoMember(2)] public int ItemId { get; set; }
    [ProtoMember(3)] public int TicketTid { get; set; }
}

/// <summary>Shop 校验商品后生成的报价。价格、每份数量和限额均来自服务端配置。</summary>
[ProtoContract]
public sealed class RpcShopPurchase : IMessage
{
    [ProtoMember(1)] public int Tid { get; set; }
    [ProtoMember(2)] public int Quantity { get; set; }
    [ProtoMember(3)] public int Units { get; set; }
    [ProtoMember(4)] public int Price { get; set; }
    [ProtoMember(5)] public int DailyLimit { get; set; }
}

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
    [ProtoMember(13)] public long Exp { get; set; }
}

/// <summary>存位置（场景 → Base）。</summary>
[ProtoContract]
public sealed class RpcSavePosReq : IMessage
{
    [ProtoMember(1)] public int MapId { get; set; }
    [ProtoMember(2)] public float X { get; set; }
    [ProtoMember(3)] public float Z { get; set; }
    // 会话内的最后一个序号专用于离场。重试沿用首次生成的版本。
    public const long Final = long.MaxValue;
    [ProtoMember(4)] public long Sequence { get; set; }
}

public enum PositionStatus
{
    Unknown, Accepted, Committed, Rejected, Superseded, Conflict, Missing
}

[ProtoContract]
public sealed class RpcPositionResult : IMessage
{
    [ProtoMember(1)] public PositionStatus Status { get; set; }
    [ProtoMember(2)] public long Epoch { get; set; }
    [ProtoMember(3)] public long Sequence { get; set; }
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
public sealed class RpcProgressResult : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public int Level { get; set; }
    [ProtoMember(3)] public long Exp { get; set; }
    [ProtoMember(4)] public bool LevelUp { get; set; }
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
    [ProtoMember(3)] public long AuctionId { get; set; }
    [ProtoMember(4)] public long Price { get; set; }
    [ProtoMember(5)] public long ExpireAt { get; set; }
    [ProtoMember(6)] public byte Mode { get; set; }
    [ProtoMember(7)] public long BuyoutPrice { get; set; }
}

[ProtoContract]
public sealed class RpcEscrowResp : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public int Tid { get; set; }
    [ProtoMember(3)] public int Num { get; set; }
}
