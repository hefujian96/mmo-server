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
}

[ProtoContract]
public sealed class ReqAuctionSell : IMessage
{
    [ProtoMember(1)] public long InstanceId { get; set; }
    [ProtoMember(2)] public long Price { get; set; }
    [ProtoMember(3)] public int Tid { get; set; }
    [ProtoMember(4)] public int Num { get; set; }
}

[ProtoContract]
public sealed class ReqAuctionBuy : IMessage
{
    [ProtoMember(1)] public long AuctionId { get; set; }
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
}

[ProtoContract]
public sealed class ReqMailClaim : IMessage
{
    [ProtoMember(1)] public long MailId { get; set; }
}

/// <summary>一键领取所有可领邮件（最多 50 封/次）。</summary>
[ProtoContract]
public sealed class ReqMailClaimAll : IMessage
{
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
    [ProtoMember(3)] public int Num { get; set; } = 1;
    [ProtoMember(4)] public string Desc { get; set; } = "";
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
    [ProtoMember(1)] public int Tid { get; set; }

    /// <summary>买几份（每份 Num 个），1~99。</summary>
    [ProtoMember(2)] public int Num { get; set; } = 1;
}

[ProtoContract]
public sealed class ResShopBuy : IMessage
{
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