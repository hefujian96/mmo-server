using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

// ============================ 场景服务的进程间协议 ============================

/// <summary>进入场景（网关 → 场景）。</summary>
[ProtoContract]
public sealed class RpcEnterSceneReq : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public long AccountId { get; set; }
    [ProtoMember(3)] public string Name { get; set; } = "";
    [ProtoMember(4)] public int Level { get; set; }
    [ProtoMember(5)] public int Hp { get; set; }
    [ProtoMember(6)] public int MaxHp { get; set; }
    [ProtoMember(7)] public int Mp { get; set; }
    [ProtoMember(8)] public int MaxMp { get; set; }
    [ProtoMember(9)] public int MapId { get; set; }
    [ProtoMember(10)] public float X { get; set; }
    [ProtoMember(11)] public float Z { get; set; }

    /// <summary>
    /// 网关的回推地址：场景要用它把该玩家的推送发回**这台**网关。
    /// <para>多网关部署时，场景不能按服务名瞎发 —— 玩家的连接只在一台上。</para>
    /// </summary>
    [ProtoMember(12)] public string PushHost { get; set; } = "";
    [ProtoMember(13)] public int PushPort { get; set; }
    [ProtoMember(14)] public long Exp { get; set; }
}

[ProtoContract]
public sealed class RpcEnterSceneResp : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long WorldId { get; set; }
    [ProtoMember(3)] public int SceneId { get; set; }
    [ProtoMember(4)] public float X { get; set; }
    [ProtoMember(5)] public float Z { get; set; }
    [ProtoMember(6)] public int Hp { get; set; }
    [ProtoMember(7)] public int MaxHp { get; set; }
    [ProtoMember(8)] public int Mp { get; set; }
    [ProtoMember(9)] public int MaxMp { get; set; }
}

[ProtoContract]
public sealed class RpcLeaveSceneReq : IMessage
{
    [ProtoMember(1)] public byte Reason { get; set; }
}

[ProtoContract]
public sealed class RpcMoveReq : IMessage
{
    [ProtoMember(1)] public float X { get; set; }
    [ProtoMember(2)] public float Z { get; set; }
}

[ProtoContract]
public sealed class RpcCastReq : IMessage
{
    [ProtoMember(1)] public int SkillId { get; set; }
    [ProtoMember(2)] public long TargetWorldId { get; set; }
}

[ProtoContract]
public sealed class RpcTargetReq : IMessage
{
    [ProtoMember(1)] public long TargetWorldId { get; set; }
}

/// <summary>网关 → 场景：该玩家的下行拥塞等级。</summary>
[ProtoContract]
public sealed class RpcCongestionReq : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public int Level { get; set; }
}

// ------------------------------------------------------------------
//  反向推送：场景 → 网关 → 客户端
// ------------------------------------------------------------------

[ProtoContract]
public sealed class GatewayPushItem
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public uint MsgId { get; set; }

    /// <summary>已经编码好的消息体（不含帧头）。</summary>
    [ProtoMember(3)] public byte[] Body { get; set; }

    /// <summary>payload 的真实长度（Body 可能是池里租来的更大缓冲，0 表示等于 Body.Length）。</summary>
    [ProtoMember(4)] public int BodyLen { get; set; }
    [ProtoMember(5)] public long SessionEpoch { get; set; }

    /// <summary>入队时刻（TickCount64），只用于场景侧统计积压年龄，不上线。</summary>
    public long EnqueuedMs;

    // 零值由 protobuf 省略，仅同机隔离测试携带。
    [ProtoMember(6)] public int ProbeStamp { get; set; }

    /// <summary>
    /// Body 是否来自场景的 body 池（发送完成后要归还）。
    /// <para>只有"单所有者"的包（状态包）才为 true；Broadcast 共享同一个 byte[]，不能归还。</para>
    /// </summary>
    public bool Owned;
}

/// <summary>
/// 一次推送批次。场景每帧把要发的包攒起来，**一次 RPC 发一批**，
/// 而不是每个包一次 RPC（否则 1 万玩家会把 RPC 打爆）。
/// </summary>
[ProtoContract]
public sealed class GatewayPushBatch : IMessage
{
    [ProtoMember(1)] public GatewayPushItem[] Items { get; set; }
}
