using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

// =====================================================================
//  聊天：客户端协议
//  ------------------------------------------------------------------
//  投递拓扑（见 docs/聊天系统升级方案.md）：
//    世界/场景：Chat 只发 **1 条频道事件** → 各网关本地 fan-out；
//    公会/私聊：Chat 按 **目标 pid 定向** → 复用网关已有的 GatewayPush 批次链路。
//  "消息体"统一是 ChatMsgBody，历史行 / 实时推送 / 批量包共用同一个结构。
// =====================================================================

/// <summary>频道号。与客户端约定，不要随意改。</summary>
public static class ChatChannel
{
    public const byte World = 0;
    public const byte Scene = 1;
    public const byte Guild = 2;
    public const byte Private = 3;

    /// <summary>系统公告（P1）：只有服务端能发。</summary>
    public const byte System = 4;

    public static string Name(byte ch) => ch switch
    {
        World => "world",
        Scene => "scene",
        Guild => "guild",
        Private => "private",
        System => "system",
        _ => "unknown",
    };
}

/// <summary>
/// 一条聊天消息的内容块。
/// <para>
/// 展示信息用 <see cref="PlayerBrief"/> 快照（名字/等级/职业），**按"发送那一刻"记录**：
/// 改名或升级后，旧消息仍显示当时的名字/等级——这是聊天的正确语义。
/// </para>
/// <para>
/// 只存/只传"显示需要的最小集"：10 万在线时单条消息的每个字节都会被乘以投递次数，
/// 所以头像 URL / 公会名这类长字段不进消息体，需要时由客户端另外查。
/// </para>
/// </summary>
[ProtoContract]
public sealed class ChatMsgBody
{
    /// <summary>服务端分配的全局单调递增序号（也可当历史分页游标）。</summary>
    [ProtoMember(1)] public long ServerMsgId { get; set; }

    [ProtoMember(2)] public byte Channel { get; set; }

    /// <summary>发送者快照（PlayerId/Name/Level/Job）。</summary>
    [ProtoMember(3)] public PlayerBrief From { get; set; }

    [ProtoMember(4)] public string Content { get; set; } = "";

    /// <summary>Unix 秒。</summary>
    [ProtoMember(5)] public long CreatedAt { get; set; }

    /// <summary>场景频道用：发送时所在 SceneKey。</summary>
    [ProtoMember(6)] public long SceneKey { get; set; }

    /// <summary>公会频道用：发送时所在公会。</summary>
    [ProtoMember(7)] public long GuildId { get; set; }

    /// <summary>私聊用：接收者 pid（服务端填，客户端据此归到哪个会话）。</summary>
    [ProtoMember(8)] public long TargetPid { get; set; }

    /// <summary>@提及（P1）。</summary>
    [ProtoMember(9)] public long[] MentionPids { get; set; }
}

/// <summary>发一条聊天消息。</summary>
[ProtoContract]
public sealed class ReqChatSend : IMessage
{
    [ProtoMember(1)] public byte Channel { get; set; }

    /// <summary>私聊目标；其它频道忽略。</summary>
    [ProtoMember(2)] public long TargetPid { get; set; }

    [ProtoMember(3)] public string Content { get; set; } = "";

    /// <summary>客户端消息 id：重发时用它做幂等去重，回执里原样带回。</summary>
    [ProtoMember(4)] public long ClientMsgId { get; set; }

    /// <summary>
    /// @提及的目标（显式传 pid，服务端只保留在线的、限量）。
    /// <para>不在内容里做 "@名字" 解析：名字可以重复/改名，解析出来的 pid 不可信。</para>
    /// </summary>
    [ProtoMember(5)] public long[] MentionPids { get; set; }
}

/// <summary>发送回执。**只带序号**——消息体统一走 <see cref="ResChatMessage"/> 推送。</summary>
[ProtoContract]
public sealed class ResChatSend : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long ClientMsgId { get; set; }
    [ProtoMember(3)] public long ServerMsgId { get; set; }
    [ProtoMember(4)] public string Message { get; set; } = "";
}

/// <summary>实时推送（单条）。</summary>
[ProtoContract]
public sealed class ResChatMessage : IMessage
{
    [ProtoMember(1)] public ChatMsgBody Msg { get; set; }
}

/// <summary>
/// 批量推送（P1 预留）。
/// <para>网关侧 fan-out 目前一条事件对应一条 <see cref="ResChatMessage"/>；
/// 需要合并时由网关把同一窗口的多条装进这里，客户端只需实现一种解析。</para>
/// </summary>
[ProtoContract]
public sealed class ResChatBatch : IMessage
{
    [ProtoMember(1)] public ChatMsgBody[] Messages { get; set; }
}

/// <summary>拉历史。</summary>
[ProtoContract]
public sealed class ReqChatHistory : IMessage
{
    [ProtoMember(1)] public byte Channel { get; set; }

    /// <summary>世界/系统不用；场景填 SceneKey，公会填 GuildId，私聊填对方 pid。</summary>
    [ProtoMember(2)] public long ScopeId { get; set; }

    [ProtoMember(3)] public int Count { get; set; }

    /// <summary>游标：只要 ServerMsgId 小于它的消息（0 = 最新）。</summary>
    [ProtoMember(4)] public long BeforeMsgId { get; set; }
}

[ProtoContract]
public sealed class ResChatHistory : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }

    /// <summary>按 ServerMsgId 升序。</summary>
    [ProtoMember(2)] public ChatMsgBody[] Lines { get; set; }

    /// <summary>下一页游标（0 = 没有更早的了）。</summary>
    [ProtoMember(3)] public long NextBeforeMsgId { get; set; }

    [ProtoMember(4)] public string Message { get; set; } = "";
}

/// <summary>拉黑 / 解除拉黑。</summary>
[ProtoContract]
public sealed class ReqChatBlock : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }

    /// <summary>true = 拉黑，false = 解除。</summary>
    [ProtoMember(2)] public bool Block { get; set; }
}

[ProtoContract]
public sealed class ResChatBlock : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long TargetPid { get; set; }
    [ProtoMember(3)] public bool Blocked { get; set; }
    [ProtoMember(4)] public string Message { get; set; } = "";
}

/// <summary>查自己的黑名单（重登后恢复设置用）。</summary>
[ProtoContract]
public sealed class ReqChatBlockList : IMessage
{
}

[ProtoContract]
public sealed class ResChatBlockList : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long[] TargetPids { get; set; }
    [ProtoMember(3)] public string Message { get; set; } = "";
}

// =====================================================================
//  聊天：内部 RPC
// =====================================================================

/// <summary>网关 → Chat：登记在线/路由（选角成功、进图成功各报一次）。</summary>
[ProtoContract]
public sealed class RpcChatRoute : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }

    /// <summary>该玩家所在网关的 **推送端口**（场景/聊天事件都发这里）。</summary>
    [ProtoMember(2)] public string Host { get; set; } = "";
    [ProtoMember(3)] public int Port { get; set; }

    /// <summary>0 = 还没进场景。</summary>
    [ProtoMember(4)] public long SceneKey { get; set; }

    [ProtoMember(5)] public string Name { get; set; } = "";
    [ProtoMember(6)] public int Level { get; set; }
    [ProtoMember(7)] public int Job { get; set; }
}

/// <summary>网关 → Chat：批量续约（每 5 分钟一次，自愈 Chat 重启/漏报）。</summary>
[ProtoContract]
public sealed class RpcChatRouteBatch : IMessage
{
    [ProtoMember(1)] public RpcChatRoute[] Entries { get; set; }
}

[ProtoContract]
public sealed class RpcChatLeave : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }

    /// <summary>
    /// 上报方的网关地址。
    /// <para>**必须校验**：玩家换网关重连（顶号）时，旧网关的 Leave 会晚于新网关的 Route 到达，
    /// 不比对地址就会把新路由删掉——那个玩家从此收不到任何频道消息。</para>
    /// </summary>
    [ProtoMember(2)] public string Host { get; set; } = "";
    [ProtoMember(3)] public int Port { get; set; }
}

/// <summary>Chat → 网关：一条频道事件（世界/场景），由网关本地过滤后 fan-out。</summary>
[ProtoContract]
public sealed class ChatBroadcastEvt : IMessage
{
    [ProtoMember(1)] public ChatMsgBody Msg { get; set; }
}

// =====================================================================
//  公会成员同步：Center → Chat
//  ------------------------------------------------------------------
//  Chat 需要 pid→guild / guild→members 才能做公会频道的定向投递。
//  Center 是公会数据的唯一所有者，所以由它分片推全量：
//    · Chat 启动时发 GuildSyncNow 触发一次；
//    · Center 每 60s 检查版本号，有变化就重推全量（分片），自然自愈。
//  全量而不是增量：公会成员变更是低频事件，全量省掉"漏一条增量就永久错"的风险。
// =====================================================================

[ProtoContract]
public sealed class RpcGuildSyncNow : IMessage
{
}

/// <summary>一条"公会-成员"对。</summary>
[ProtoContract]
public sealed class GuildMemberPair
{
    [ProtoMember(1)] public long GuildId { get; set; }
    [ProtoMember(2)] public long PlayerId { get; set; }
}

/// <summary>公会成员全量同步的一个分片。</summary>
[ProtoContract]
public sealed class RpcGuildSyncChunk : IMessage
{
    /// <summary>数据版本：变化时递增，Chat 用它识别"新的一轮同步"。</summary>
    [ProtoMember(1)] public long Version { get; set; }

    [ProtoMember(2)] public int ChunkIndex { get; set; }
    [ProtoMember(3)] public int ChunkCount { get; set; }

    [ProtoMember(4)] public GuildMemberPair[] Pairs { get; set; }
}

// =====================================================================
//  玩家资料（点名字看资料）
// =====================================================================

/// <summary>客户端：查别人资料。</summary>
[ProtoContract]
public sealed class ReqPlayerProfile : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
}

[ProtoContract]
public sealed class ResPlayerProfile : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long PlayerId { get; set; }
    [ProtoMember(3)] public string Name { get; set; } = "";
    [ProtoMember(4)] public int Level { get; set; }
    [ProtoMember(5)] public int Job { get; set; }

    [ProtoMember(6)] public long GuildId { get; set; }
    [ProtoMember(7)] public string GuildName { get; set; } = "";
    [ProtoMember(8)] public byte GuildPosition { get; set; }

    /// <summary>最后所在地图（离线也能查）。</summary>
    [ProtoMember(9)] public int MapId { get; set; }

    [ProtoMember(10)] public string Message { get; set; } = "";
}

/// <summary>网关/聊天 → Base：取玩家基础资料（带 30s 缓存，离线可查）。</summary>
[ProtoContract]
public sealed class RpcProfileReq : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
}

[ProtoContract]
public sealed class RpcProfileResp : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long PlayerId { get; set; }
    [ProtoMember(3)] public string Name { get; set; } = "";
    [ProtoMember(4)] public int Level { get; set; }
    [ProtoMember(5)] public int Job { get; set; }
    [ProtoMember(6)] public int MapId { get; set; }
}

/// <summary>网关 → Center：玩家上下线通知（好友列表在线状态用）。</summary>
[ProtoContract]
public sealed class RpcFriendOnline : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = "";
    [ProtoMember(3)] public bool Online { get; set; }

    /// <summary>等级（好友列表展示用；网关会话里已有，省一次查库）。</summary>
    [ProtoMember(4)] public int Level { get; set; }
}

/// <summary>Center → Base：批量取玩家资料（好友/公会成员补名字，避免 N 次 RPC）。</summary>
[ProtoContract]
public sealed class RpcProfilesReq : IMessage
{
    [ProtoMember(1)] public long[] Pids { get; set; }
}

[ProtoContract]
public sealed class RpcProfilesResp : IMessage
{
    [ProtoMember(1)] public RpcProfileResp[] Items { get; set; }
}

/// <summary>网关 → Center：取某玩家所在公会。</summary>
[ProtoContract]
public sealed class RpcGuildOfPlayerReq : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
}

[ProtoContract]
public sealed class RpcGuildOfPlayerResp : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long GuildId { get; set; }
    [ProtoMember(3)] public string GuildName { get; set; } = "";
    [ProtoMember(4)] public byte Position { get; set; }
}

// =====================================================================
//  聊天治理：管理接口（内部 RPC，只有内网能调；P2 再包一层管理工具/HTTP）
// =====================================================================

/// <summary>禁言 / 解除禁言。`Seconds &lt;= 0` 表示解除。</summary>
[ProtoContract]
public sealed class RpcChatMute : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }

    /// <summary>禁言时长（秒）；0 或负数 = 解除。</summary>
    [ProtoMember(2)] public int Seconds { get; set; }

    [ProtoMember(3)] public string Reason { get; set; } = "";
}

[ProtoContract]
public sealed class RpcChatMuteResp : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long PlayerId { get; set; }

    /// <summary>解除禁言时为 0；否则为到期时间（Unix 毫秒）。</summary>
    [ProtoMember(3)] public long UntilUnixMs { get; set; }

    [ProtoMember(4)] public string Message { get; set; } = "";
}

/// <summary>发一条系统公告（频道 4）。</summary>
[ProtoContract]
public sealed class RpcChatAnnounce : IMessage
{
    [ProtoMember(1)] public string Content { get; set; } = "";
}

// =====================================================================
//  推送总线：任意服务 → Chat → 网关 → 指定玩家
// =====================================================================

/// <summary>
/// 按 pid 推送一条**已经编码好**的消息。
/// <para>
/// 为什么把编码留给调用方：Chat 不该认识业务消息（通知/邮件提示/活动开奖都是别人的协议）。
/// 调用方用 <c>RpcCodec.Serialize(msg)</c> 编码，Chat 只负责查路由 + 交给网关。
/// </para>
/// </summary>
[ProtoContract]
public sealed class RpcChatPush : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }

    /// <summary>客户端消息号（例如 <see cref="Mmo.Shared.Protocol.Msg.ResNotify"/>）。</summary>
    [ProtoMember(2)] public uint MsgId { get; set; }

    /// <summary>已编码的消息体（不含帧头）。</summary>
    [ProtoMember(3)] public byte[] Body { get; set; }
}

// =====================================================================
//  P2：Battle 服务需要的玩家战力快照（Base 是属性唯一来源）
// =====================================================================

[ProtoContract]
public sealed class RpcPlayerStatsReq : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
}

[ProtoContract]
public sealed class RpcPlayerStatsResp : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long PlayerId { get; set; }
    [ProtoMember(3)] public string Name { get; set; } = "";
    [ProtoMember(4)] public int Level { get; set; }
    [ProtoMember(5)] public int Attack { get; set; }
    [ProtoMember(6)] public int Defense { get; set; }
    [ProtoMember(7)] public int MaxHp { get; set; }
}

/// <summary>
/// 原子发奖：金币 + 物品一次完成。
/// <para>
/// 为什么需要它：邮件领取如果分两次调 AddCoin / AddItem，第二次失败时第一次已经生效，
/// 调用方无论"标记已领"还是"不标记"都会错（丢奖励或重复发）。放进 Base 内部一次做完，
/// 物品失败时把金币回滚掉，调用方只需要一个布尔结果。
/// </para>
[ProtoContract]
public sealed class RpcGrantRewardReq : IMessage
{
    [ProtoMember(1)] public long Coin { get; set; }
    [ProtoMember(2)] public int Tid { get; set; }
    [ProtoMember(3)] public int Num { get; set; }
    [ProtoMember(4)] public string Reason { get; set; } = "";

    /// <summary>经验（副本结算用：金币+物品+经验一次提交）。</summary>
    [ProtoMember(5)] public long Exp { get; set; }
}