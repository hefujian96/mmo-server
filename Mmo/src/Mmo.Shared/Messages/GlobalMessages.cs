using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

// ============================ 全局服务 ============================

// ---------------- 公会 ----------------

[ProtoContract]
public sealed class ReqGuildCreate : IMessage
{
    [ProtoMember(1)] public string Name { get; set; }
}

[ProtoContract]
public sealed class ReqGuildJoin : IMessage
{
    [ProtoMember(1)] public long GuildId { get; set; }

    /// <summary>申请人名字：由网关用会话盖章，服务端不信任客户端自报。</summary>
    [ProtoMember(2)] public string Name { get; set; }
}

[ProtoContract]
public sealed class ReqGuildLeave : IMessage
{
}

[ProtoContract]
public sealed class ReqGuildInfo : IMessage
{
    [ProtoMember(1)] public long GuildId { get; set; }
}

/// <summary>审批入会申请（会长/副会长）。</summary>
[ProtoContract]
public sealed class ReqGuildApprove : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public bool Accept { get; set; }
}

[ProtoContract]
public sealed class ReqGuildApplyList : IMessage
{
}

[ProtoContract]
public sealed class GuildApplyInfo
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = "";
    [ProtoMember(3)] public int Level { get; set; }
    [ProtoMember(4)] public long CreatedAt { get; set; }
}

[ProtoContract]
public sealed class ResGuildApplies : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public GuildApplyInfo[] Applies { get; set; }
    [ProtoMember(3)] public string Message { get; set; } = "";
}

/// <summary>踢人（会长/副会长）。</summary>
[ProtoContract]
public sealed class ReqGuildKick : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
}

/// <summary>
/// 改职位：0 成员 / 1 副会长 / 2 会长。
/// 传 2 等价于**转让会长**（原会长降为 1）；只有会长能改。
/// </summary>
[ProtoContract]
public sealed class ReqGuildSetPosition : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
    [ProtoMember(2)] public byte Position { get; set; }
}

/// <summary>改公会公告（会长/副会长）。</summary>
[ProtoContract]
public sealed class ReqGuildSetNotice : IMessage
{
    [ProtoMember(1)] public string Content { get; set; } = "";
}

[ProtoContract]
public sealed class GuildMemberInfo
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public string Name { get; set; }
    [ProtoMember(3)] public byte Position { get; set; }
    [ProtoMember(4)] public long Contribution { get; set; }

    /// <summary>P1：公会在线名单（网关上下线通知维护）。</summary>
    [ProtoMember(5)] public bool Online { get; set; }
}

[ProtoContract]
public sealed class ResGuild : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long GuildId { get; set; }
    [ProtoMember(3)] public string Name { get; set; }
    [ProtoMember(4)] public int Level { get; set; }
    [ProtoMember(5)] public long LeaderPid { get; set; }
    [ProtoMember(6)] public GuildMemberInfo[] Members { get; set; }
    [ProtoMember(7)] public string Message { get; set; }

    /// <summary>公会公告（包 2 新增；DB 的 guild.notice 列一直存在但没接线）。</summary>
    [ProtoMember(8)] public string Notice { get; set; } = "";

    /// <summary>公会经验（预留，暂无玩法）。</summary>
    [ProtoMember(9)] public long Exp { get; set; }

    /// <summary>成员数（服务端维护的 memberCnt，用于人数上限判断）。</summary>
    [ProtoMember(10)] public int MemberCount { get; set; }
}

// ---------------- 好友 ----------------

[ProtoContract]
public sealed class ReqFriendAdd : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }

    /// <summary>申请人名字：由网关用会话盖章。</summary>
    [ProtoMember(2)] public string Name { get; set; }
}

/// <summary>同意/拒绝好友申请。</summary>
[ProtoContract]
public sealed class ReqFriendApprove : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
    [ProtoMember(2)] public bool Accept { get; set; }
}

[ProtoContract]
public sealed class ReqFriendApplyList : IMessage
{
}

[ProtoContract]
public sealed class FriendApplyInfo
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = "";
    [ProtoMember(3)] public long CreatedAt { get; set; }
}

[ProtoContract]
public sealed class ResFriendApplies : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public FriendApplyInfo[] Applies { get; set; }
    [ProtoMember(3)] public string Message { get; set; } = "";
}

[ProtoContract]
public sealed class ReqFriendRemove : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
}

[ProtoContract]
public sealed class ReqFriendList : IMessage
{
}

[ProtoContract]
public sealed class FriendInfo
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public string Name { get; set; }
    [ProtoMember(3)] public bool Online { get; set; }

    /// <summary>等级（批量资料补齐；0 = 未知）。</summary>
    [ProtoMember(4)] public int Level { get; set; }

    /// <summary>P1：我给这个好友起的备注（只对自己可见）。</summary>
    [ProtoMember(5)] public string Remark { get; set; } = "";
}

[ProtoContract]
public sealed class ResFriend : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public FriendInfo[] Friends { get; set; }
    [ProtoMember(3)] public string Message { get; set; }
}

// ---------------- 队伍 ----------------

[ProtoContract]
public sealed class TeamMemberInfo
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = "";
    [ProtoMember(3)] public int Level { get; set; }
    [ProtoMember(4)] public bool Online { get; set; }
}

[ProtoContract]
public sealed class ResTeam : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long TeamId { get; set; }
    [ProtoMember(3)] public long LeaderPid { get; set; }
    [ProtoMember(4)] public TeamMemberInfo[] Members { get; set; }
    [ProtoMember(5)] public string Message { get; set; } = "";
}

/// <summary>创建队伍（已在队伍里会失败）。</summary>
[ProtoContract]
public sealed class ReqTeamCreate : IMessage
{
}

/// <summary>
/// 邀请入队。P0 语义：**邀请即入队**（不做二次确认），队长才能邀请。
/// 后续要做"被邀请人同意"时，这里加一个待确认列表即可。
/// </summary>
[ProtoContract]
public sealed class ReqTeamInvite : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
}

[ProtoContract]
public sealed class ReqTeamLeave : IMessage
{
}

[ProtoContract]
public sealed class ReqTeamKick : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
}

[ProtoContract]
public sealed class ReqTeamInfo : IMessage
{
}

/// <summary>转让队长。</summary>
[ProtoContract]
public sealed class ReqTeamSetLeader : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
}

// ---------------- 排行 ----------------

[ProtoContract]
public sealed class ReqRankTop : IMessage
{
    /// <summary>1 = 等级榜，2 = 金币榜。</summary>
    [ProtoMember(1)] public int Type { get; set; }
    [ProtoMember(2)] public int Count { get; set; }
}

[ProtoContract]
public sealed class RankEntry
{
    [ProtoMember(1)] public int Rank { get; set; }
    [ProtoMember(2)] public long PlayerId { get; set; }
    [ProtoMember(3)] public string Name { get; set; }
    [ProtoMember(4)] public long Score { get; set; }
}

[ProtoContract]
public sealed class ResRank : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public RankEntry[] Entries { get; set; }
}

/// <summary>查我的排名。</summary>
[ProtoContract]
public sealed class ReqRankMyRank : IMessage
{
    /// <summary>1 = 等级榜，2 = 金币榜。</summary>
    [ProtoMember(1)] public int Type { get; set; }
}

[ProtoContract]
public sealed class ResRankMyRank : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }

    /// <summary>名次（1 起；0 = 未上榜）。</summary>
    [ProtoMember(2)] public int Rank { get; set; }

    [ProtoMember(3)] public long Score { get; set; }

    [ProtoMember(4)] public int Type { get; set; }

    [ProtoMember(5)] public string Message { get; set; } = "";
}

// ---------------- 拍卖 ----------------

[ProtoContract]
public sealed class ReqAuctionList : IMessage
{
    [ProtoMember(1)] public int Page { get; set; }
    [ProtoMember(2)] public int PageSize { get; set; }
}

[ProtoContract]
public sealed class AuctionItem
{
    [ProtoMember(1)] public long AuctionId { get; set; }
    [ProtoMember(2)] public long SellerPid { get; set; }
    [ProtoMember(3)] public long InstanceId { get; set; }
    [ProtoMember(4)] public int Tid { get; set; }
    [ProtoMember(5)] public int Num { get; set; }
    [ProtoMember(6)] public long Price { get; set; }
    [ProtoMember(7)] public long ExpireAt { get; set; }

    // ---- 竞价（P2）----

    /// <summary>0 一口价 / 1 竞价。</summary>
    [ProtoMember(8)] public int Mode { get; set; }

    /// <summary>当前最高价（竞价模式）。</summary>
    [ProtoMember(9)] public long CurBid { get; set; }

    /// <summary>竞价模式的一口价（0 = 没有）。</summary>
    [ProtoMember(10)] public long BuyoutPrice { get; set; }

    /// <summary>下一次出价的最小值（客户端直接拿来校验）。</summary>
    [ProtoMember(11)] public long MinNext { get; set; }

    [ProtoMember(12)] public int BidCount { get; set; }
}

[ProtoContract]
public sealed class ReqAuctionSell : IMessage
{
    [ProtoMember(1)] public long InstanceId { get; set; }

    /// <summary>一口价模式 = 售价；竞价模式 = 起拍价。</summary>
    [ProtoMember(2)] public long Price { get; set; }

    [ProtoMember(3)] public int Tid { get; set; }
    [ProtoMember(4)] public int Num { get; set; }

    /// <summary>0 一口价 / 1 竞价。</summary>
    [ProtoMember(5)] public int Mode { get; set; }

    /// <summary>竞价模式的一口价（0 = 没有，可被高于它的出价直接买断）。</summary>
    [ProtoMember(6)] public long BuyoutPrice { get; set; }

    /// <summary>竞价时长（秒）；0 = 服务端默认，服务端会夹在 [10, 7200]。</summary>
    [ProtoMember(7)] public int DurationSeconds { get; set; }
    [ProtoMember(8)] public string OrderId { get; set; }
}

/// <summary>出价（竞价模式）。金币会在出价时从买家扣除并冻结，被超越时自动退回。</summary>
[ProtoContract]
public sealed class ReqAuctionBid : IMessage
{
    [ProtoMember(1)] public long AuctionId { get; set; }
    [ProtoMember(2)] public long Price { get; set; }
    [ProtoMember(3)] public string OrderId { get; set; }
}

[ProtoContract]
public sealed class ResAuctionBid : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long AuctionId { get; set; }

    /// <summary>当前最高价（本次出价成功就是自己出的价）。</summary>
    [ProtoMember(3)] public long CurBid { get; set; }

    [ProtoMember(4)] public long MinNext { get; set; }
    [ProtoMember(5)] public long EndAt { get; set; }

    /// <summary>是否被一口价直接买断成交。</summary>
    [ProtoMember(6)] public bool BoughtOut { get; set; }

    [ProtoMember(7)] public string Message { get; set; } = "";
    [ProtoMember(8)] public string OrderId { get; set; }
}

[ProtoContract]
public sealed class ReqAuctionBuy : IMessage
{
    [ProtoMember(1)] public long AuctionId { get; set; }
    [ProtoMember(2)] public string OrderId { get; set; }
}

[ProtoContract]
public sealed class ReqAuctionCancel : IMessage
{
    [ProtoMember(1)] public long AuctionId { get; set; }
}

[ProtoContract]
public sealed class ResAuction : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public AuctionItem[] Items { get; set; }
    [ProtoMember(3)] public long AuctionId { get; set; }
    [ProtoMember(4)] public string Message { get; set; }
    [ProtoMember(5)] public string OrderId { get; set; }
}

// ---------------- 邮件 ----------------

[ProtoContract]
public sealed class ReqMailList : IMessage
{
}

[ProtoContract]
public sealed class MailInfo
{
    [ProtoMember(1)] public long MailId { get; set; }
    [ProtoMember(2)] public long FromPid { get; set; }
    [ProtoMember(3)] public string Title { get; set; }
    [ProtoMember(4)] public string Content { get; set; }
    [ProtoMember(5)] public long Coin { get; set; }
    [ProtoMember(6)] public int ItemTid { get; set; }
    [ProtoMember(7)] public int ItemNum { get; set; }
    [ProtoMember(8)] public byte Status { get; set; }   // 0 未读 1 已读 2 已领
    [ProtoMember(9)] public long CreatedAt { get; set; }
}

[ProtoContract]
public sealed class ReqMailSend : IMessage
{
    [ProtoMember(1)] public long ToPid { get; set; }
    [ProtoMember(2)] public string Title { get; set; }
    [ProtoMember(3)] public string Content { get; set; }
    [ProtoMember(4)] public long Coin { get; set; }
    [ProtoMember(5)] public string OrderId { get; set; }
}

[ProtoContract]
public sealed class ReqMailClaim : IMessage
{
    [ProtoMember(1)] public long MailId { get; set; }
    [ProtoMember(2)] public string OrderId { get; set; }
}

/// <summary>一键领取所有可领邮件（最多 50 封/次）。</summary>
[ProtoContract]
public sealed class ReqMailClaimAll : IMessage
{
    [ProtoMember(1)] public string OrderId { get; set; }
}

[ProtoContract]
public sealed class ResMail : IMessage{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public MailInfo[] Mails { get; set; }
    [ProtoMember(3)] public long MailId { get; set; }
    [ProtoMember(4)] public long Coin { get; set; }
    [ProtoMember(5)] public int ItemTid { get; set; }
    [ProtoMember(6)] public int ItemNum { get; set; }
    [ProtoMember(7)] public string Message { get; set; }

    /// <summary>一键领取：本次领了几封。</summary>
    [ProtoMember(8)] public int ClaimedCount { get; set; }

    /// <summary>一键领取：共发多少金币。</summary>
    [ProtoMember(9)] public long ClaimedCoin { get; set; }
    [ProtoMember(10)] public string OrderId { get; set; }
}

// ---------------- 聊天 ----------------
// 聊天协议已独立到 ChatMessages.cs（四频道 + 路由 + 资料查询）。

// =====================================================================
//  P0：简单商店 / 签到 / 装备强化
// =====================================================================

[ProtoContract]
public sealed class ShopItem
{
    [ProtoMember(1)] public int Tid { get; set; }
    [ProtoMember(2)] public int Price { get; set; }
    [ProtoMember(3), System.ComponentModel.DefaultValue(1)] public int Num { get; set; } = 1;
    [ProtoMember(4)] public string Desc { get; set; } = "";

    /// <summary>每日限购份数（0 = 不限）。</summary>
    [ProtoMember(5)] public int DailyLimit { get; set; }

    /// <summary>今天已买份数（客户端用来置灰）。</summary>
    [ProtoMember(6)] public int BoughtToday { get; set; }
}

[ProtoContract]
public sealed class ReqShopList : IMessage
{
}

[ProtoContract]
public sealed class ResShop : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public ShopItem[] Items { get; set; }
    [ProtoMember(3)] public string Message { get; set; } = "";
}

[ProtoContract]
public sealed class ReqShopBuy : IMessage
{
    /// <summary>同一次购买的重试复用原号。留空兼容旧客户端，每个新请求作为一次新购买。</summary>
    [ProtoMember(3)] public string OrderId { get; set; } = "";

    [ProtoMember(1)] public int Tid { get; set; }

    /// <summary>买几份（每份 Num 个），1~99。</summary>
    [ProtoMember(2), System.ComponentModel.DefaultValue(1)] public int Num { get; set; } = 1;
}

[ProtoContract]
public sealed class ResShopBuy : IMessage
{
    [ProtoMember(7)] public string OrderId { get; set; } = "";
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public int Tid { get; set; }
    [ProtoMember(3)] public int Num { get; set; }
    [ProtoMember(4)] public long Cost { get; set; }
    [ProtoMember(5)] public long Coin { get; set; }
    [ProtoMember(6)] public string Message { get; set; } = "";
}

/// <summary>每日签到。</summary>
[ProtoContract]
public sealed class ReqSignIn : IMessage
{
}

[ProtoContract]
public sealed class ResSignIn : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }

    /// <summary>本月/累计已签天数（本次成功则已包含今天）。</summary>
    [ProtoMember(2)] public int SignedDays { get; set; }

    [ProtoMember(3)] public long RewardCoin { get; set; }
    [ProtoMember(4)] public int RewardTid { get; set; }
    [ProtoMember(5)] public int RewardNum { get; set; }
    [ProtoMember(6)] public string Message { get; set; } = "";
}

/// <summary>每日首登奖励（进图时由客户端/网关注入，一天一次）。</summary>
[ProtoContract]
public sealed class ReqDailyLogin : IMessage
{
}

[ProtoContract]
public sealed class ResDailyLogin : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public bool Granted { get; set; }
    [ProtoMember(3)] public long RewardCoin { get; set; }
    [ProtoMember(4)] public string Message { get; set; } = "";
}

[ProtoContract]
public sealed class ReqEquipStrengthen : IMessage
{
    [ProtoMember(1)] public long InstanceId { get; set; }
}

[ProtoContract]
public sealed class ResEquipStrengthen : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long InstanceId { get; set; }
    [ProtoMember(3)] public int Strengthen { get; set; }
    [ProtoMember(4)] public long Cost { get; set; }
    [ProtoMember(5)] public long Coin { get; set; }
    [ProtoMember(6)] public string Message { get; set; } = "";
}

// =====================================================================
//  P1：社交闭环（备注 / 黑名单）
// =====================================================================

/// <summary>给好友改备注（只对自己可见）。空字符串 = 清除备注。</summary>
[ProtoContract]
public sealed class ReqFriendRemark : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
    [ProtoMember(2)] public string Remark { get; set; } = "";
}

/// <summary>拉黑 / 取消拉黑（社交黑名单，屏蔽好友申请、公会邀请、陌生人私聊入口）。</summary>
[ProtoContract]
public sealed class ReqFriendBlock : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
    [ProtoMember(2)] public bool Block { get; set; }
}

[ProtoContract]
public sealed class ReqFriendBlockList : IMessage
{
}

[ProtoContract]
public sealed class ResSocialBlocks : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long[] TargetPids { get; set; }
    [ProtoMember(3)] public string Message { get; set; } = "";
}

// =====================================================================
//  P1：通用通知（System 模块，服务端主动下发）
// =====================================================================

/// <summary>通知类型（客户端的提示/红点按它分类）。</summary>
public static class NotifyKind
{
    public const int FriendApply = 1;        // 有人加你好友        Arg1 = 申请人 pid
    public const int FriendAccepted = 2;     // 好友申请被同意      Arg1 = 对方 pid
    public const int FriendRejected = 3;     // 好友申请被拒绝      Arg1 = 对方 pid
    public const int GuildApplyReceived = 4; // 公会有入会申请      Arg1 = 申请人 pid
    public const int GuildApproved = 5;      // 入会申请通过        Arg1 = 公会 id
    public const int GuildRejected = 6;      // 入会申请被拒        Arg1 = 公会 id
    public const int GuildKicked = 7;        // 被踢出公会          Arg1 = 公会 id
    public const int FriendOnline = 8;       // 好友上线            Arg1 = 对方 pid
    public const int AppearanceChanged = 9;  // 外观变更            Arg1 = kind, Arg2 = itemId
    public const int HomeLevelUp = 10;       // 家园升级
}

/// <summary>
/// 服务端主动通知。走 **Chat 的按 pid 推送总线**（复用在线路由表），
/// 所以任何服务（Center/Activity/…）都能给某个在线玩家发一条提示。
/// </summary>
[ProtoContract]
public sealed class ResNotify : IMessage
{
    [ProtoMember(1)] public int Kind { get; set; }
    [ProtoMember(2)] public string Text { get; set; } = "";
    [ProtoMember(3)] public long Arg1 { get; set; }
    [ProtoMember(4)] public long Arg2 { get; set; }
}

// =====================================================================
//  P1：Activity 服务（活动列表）
// =====================================================================

[ProtoContract]
public sealed class ActivityInfo
{
    [ProtoMember(1)] public int Id { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = "";
    [ProtoMember(3)] public string Desc { get; set; } = "";

    /// <summary>0 未开始 / 1 进行中 / 2 已结束。</summary>
    [ProtoMember(4)] public int State { get; set; }

    [ProtoMember(5)] public long StartAt { get; set; }
    [ProtoMember(6)] public long EndAt { get; set; }
}

[ProtoContract]
public sealed class ReqActivityList : IMessage
{
}

[ProtoContract]
public sealed class ResActivityList : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public ActivityInfo[] Activities { get; set; }
    [ProtoMember(3)] public string Message { get; set; } = "";
}

// =====================================================================
//  P1：Life 服务（时装 / 坐骑 / 宠物 / 图鉴）
// =====================================================================

[ProtoContract]
public sealed class LifeItem
{
    /// <summary>1 = 时装，2 = 坐骑，3 = 宠物。</summary>
    [ProtoMember(1)] public int Kind { get; set; }

    [ProtoMember(2)] public int ItemId { get; set; }
    [ProtoMember(3)] public string Name { get; set; } = "";
    [ProtoMember(4)] public string Desc { get; set; } = "";
    [ProtoMember(5)] public bool Owned { get; set; }
    [ProtoMember(6)] public bool Equipped { get; set; }

    /// <summary>解锁需要的券 tid（客户端提示用）。</summary>
    [ProtoMember(7)] public int TicketTid { get; set; }
}

[ProtoContract]
public sealed class ReqLifeInfo : IMessage
{
}

[ProtoContract]
public sealed class ResLife : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public LifeItem[] Items { get; set; }
    [ProtoMember(3)] public string Message { get; set; } = "";
}

[ProtoContract]
public sealed class ReqLifeUnlock : IMessage
{
    [ProtoMember(1)] public int Kind { get; set; }
    [ProtoMember(2)] public int ItemId { get; set; }
    [ProtoMember(3)] public string OrderId { get; set; } = "";
}

[ProtoContract]
public sealed class ReqLifeEquip : IMessage
{
    [ProtoMember(1)] public int Kind { get; set; }
    [ProtoMember(2)] public int ItemId { get; set; }
}

// =====================================================================
//  P2：Battle 服务（异步竞技场）
// =====================================================================

[ProtoContract]
public sealed class ArenaOpponent
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = "";
    [ProtoMember(3)] public int Level { get; set; }

    /// <summary>战力快照（客户端用来判断打不打得过）。</summary>
    [ProtoMember(4)] public long Power { get; set; }

    [ProtoMember(5)] public int Score { get; set; }
}

[ProtoContract]
public sealed class ReqArenaInfo : IMessage
{
}

[ProtoContract]
public sealed class ResArena : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public int Score { get; set; }
    [ProtoMember(3)] public int MyRank { get; set; }
    [ProtoMember(4)] public int Wins { get; set; }
    [ProtoMember(5)] public int Losses { get; set; }
    [ProtoMember(6)] public int ChallengesLeft { get; set; }
    [ProtoMember(7)] public ArenaOpponent[] Opponents { get; set; }
    [ProtoMember(8)] public string Message { get; set; } = "";
}

[ProtoContract]
public sealed class ReqArenaChallenge : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
}

[ProtoContract]
public sealed class ResArenaResult : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public bool Win { get; set; }
    [ProtoMember(3)] public int Score { get; set; }
    [ProtoMember(4)] public int ScoreDelta { get; set; }
    [ProtoMember(5)] public int MyRank { get; set; }
    [ProtoMember(6)] public long RewardCoin { get; set; }
    [ProtoMember(7)] public int ChallengesLeft { get; set; }
    [ProtoMember(8)] public string Log { get; set; } = "";
    [ProtoMember(9)] public string Message { get; set; } = "";
}

// =====================================================================
//  P2：Dungeon 服务（副本）
// =====================================================================

[ProtoContract]
public sealed class DungeonInfo
{
    [ProtoMember(1)] public int Id { get; set; }
    [ProtoMember(2)] public string Name { get; set; } = "";
    [ProtoMember(3)] public string Desc { get; set; } = "";
    [ProtoMember(4)] public int MapId { get; set; }
    [ProtoMember(5)] public int DailyLimit { get; set; }
    [ProtoMember(6)] public int UsedToday { get; set; }
    [ProtoMember(7)] public int Remaining { get; set; }
    [ProtoMember(8)] public long RewardCoin { get; set; }
    [ProtoMember(9)] public long RewardExp { get; set; }
    [ProtoMember(10)] public int MinLevel { get; set; }

    /// <summary>进了本但还没结算的次数（客户端提示"可结算"）。</summary>
    [ProtoMember(11)] public int PendingSettle { get; set; }
}

[ProtoContract]
public sealed class ReqDungeonList : IMessage
{
}

[ProtoContract]
public sealed class ResDungeonList : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public DungeonInfo[] Dungeons { get; set; }
    [ProtoMember(3)] public string Message { get; set; } = "";
}

[ProtoContract]
public sealed class ReqDungeonEnter : IMessage
{
    [ProtoMember(1)] public int DungeonId { get; set; }
}

[ProtoContract]
public sealed class ResDungeonEnter : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public int DungeonId { get; set; }

    /// <summary>客户端拿到后走正常进图（ReqEnterScene{MapId}）。</summary>
    [ProtoMember(3)] public int MapId { get; set; }

    [ProtoMember(4)] public int UsedToday { get; set; }
    [ProtoMember(5)] public int Remaining { get; set; }
    [ProtoMember(6)] public string Message { get; set; } = "";
}

[ProtoContract]
public sealed class ReqDungeonSettle : IMessage
{
    [ProtoMember(1)] public int DungeonId { get; set; }
}

[ProtoContract]
public sealed class ResDungeonSettle : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long RewardCoin { get; set; }
    [ProtoMember(3)] public long RewardExp { get; set; }
    [ProtoMember(4)] public string Message { get; set; } = "";
}

// =====================================================================
//  P2：Home 服务（家园）
// =====================================================================

[ProtoContract]
public sealed class HomeItem
{
    [ProtoMember(1)] public int FurnitureId { get; set; }
    [ProtoMember(2)] public float X { get; set; }
    [ProtoMember(3)] public float Z { get; set; }
}

[ProtoContract]
public sealed class ReqHomeInfo : IMessage
{
}

[ProtoContract]
public sealed class ResHome : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public int Level { get; set; }
    [ProtoMember(3)] public long Exp { get; set; }
    [ProtoMember(4)] public long NextExp { get; set; }
    [ProtoMember(5)] public int Visits { get; set; }
    [ProtoMember(6)] public HomeItem[] Furniture { get; set; }
    [ProtoMember(7)] public string Message { get; set; } = "";
}

[ProtoContract]
public sealed class ReqHomePlace : IMessage
{
    [ProtoMember(1)] public int FurnitureId { get; set; }
    [ProtoMember(2)] public float X { get; set; }
    [ProtoMember(3)] public float Z { get; set; }
}

[ProtoContract]
public sealed class ReqHomeVisit : IMessage
{
    /// <summary>0 = 看自己家。</summary>
    [ProtoMember(1)] public long TargetPid { get; set; }
}

[ProtoContract]
public sealed class ResHomeVisit : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long OwnerPid { get; set; }
    [ProtoMember(3)] public string OwnerName { get; set; } = "";
    [ProtoMember(4)] public int Level { get; set; }
    [ProtoMember(5)] public long Exp { get; set; }
    [ProtoMember(6)] public long NextExp { get; set; }
    [ProtoMember(7)] public HomeItem[] Furniture { get; set; }
    [ProtoMember(8)] public string Message { get; set; } = "";
}
