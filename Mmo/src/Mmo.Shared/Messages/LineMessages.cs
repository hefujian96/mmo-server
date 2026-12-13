using ProtoBuf;
using Mmo.Shared.Protocol;

namespace Mmo.Shared.Messages;

// =====================================================================
//  Line 服务（场景分片/线路由）的 RPC 载荷
//
//  背景：一个"区"要承载 1 万 CCU，必须是多场景进程。网关不能像以前那样
//  "按最低负载连一个 scene"，否则同一个玩家的指令会打到不同场景。
//  所以引入 Line 服务：场景进程注册自己托管的 (map,line)，网进图时向它
//  申请一条线路，拿到 (SceneKey, Host, Port)，之后该玩家的所有指令都带着
//  SceneKey 发到同一个地址。
// =====================================================================

/// <summary>场景进程注册/续约：告诉 Line 服务"我托管哪个 (map,line)、地址、容量、当前人数"。</summary>
[ProtoContract]
public sealed class RpcLineRegisterReq : IMessage
{
    [ProtoMember(1)] public long SceneKey { get; set; }
    [ProtoMember(2)] public int MapId { get; set; }
    [ProtoMember(3)] public int LineId { get; set; }
    [ProtoMember(4)] public string Host { get; set; } = "";
    [ProtoMember(5)] public int Port { get; set; }
    [ProtoMember(6)] public int Capacity { get; set; }
    [ProtoMember(7)] public int Players { get; set; }
}

/// <summary>网关为进图玩家申请线路。</summary>
[ProtoContract]
public sealed class RpcLineAssignReq : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public int MapId { get; set; }
}

[ProtoContract]
public sealed class RpcLineReleaseReq : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public bool Entered { get; set; }
}

[ProtoContract]
public sealed class RpcLineUnregisterReq : IMessage
{
    /// <summary>要摘除的场景键（0 = 摘除本进程全部，由 Line 按 Host/Port 匹配）。</summary>
    [ProtoMember(1)] public long SceneKey { get; set; }
    [ProtoMember(2)] public string Host { get; set; } = "";
    [ProtoMember(3)] public int Port { get; set; }
}

/// <summary>分配结果：Code=0 表示成功。</summary>
[ProtoContract]
public sealed class RpcLineAssignResp : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long SceneKey { get; set; }
    [ProtoMember(3)] public string Host { get; set; } = "";
    [ProtoMember(4)] public int Port { get; set; }
    [ProtoMember(5)] public int LineId { get; set; }
}

/// <summary>负载上报（场景进程定期上报各线路当前人数）。</summary>
[ProtoContract]
public sealed class RpcLineReportReq : IMessage
{
    [ProtoMember(1)] public long SceneKey { get; set; }
    [ProtoMember(2)] public int Players { get; set; }
}
