using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

// ============================ M4 全局服务 ============================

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
}

// ---------------- 好友 ----------------

[ProtoContract]
public sealed class ReqFriendAdd : IMessage
{
    [ProtoMember(1)] public long TargetPid { get; set; }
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
}

[ProtoContract]
public sealed class ResFriend : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public FriendInfo[] Friends { get; set; }
    [ProtoMember(3)] public string Message { get; set; }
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

[ProtoContract]
public sealed class ResMail : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public MailInfo[] Mails { get; set; }
    [ProtoMember(3)] public long MailId { get; set; }
    [ProtoMember(4)] public long Coin { get; set; }
    [ProtoMember(5)] public int ItemTid { get; set; }
    [ProtoMember(6)] public int ItemNum { get; set; }
    [ProtoMember(7)] public string Message { get; set; }
}

// ---------------- 聊天 ----------------

[ProtoContract]
public sealed class ReqChatSend : IMessage
{
    [ProtoMember(1)] public byte Channel { get; set; }   // 0 世界 1 场景 2 公会 3 私聊
    [ProtoMember(2)] public long TargetPid { get; set; }
    [ProtoMember(3)] public string Content { get; set; }
}

[ProtoContract]
public sealed class ReqChatHistory : IMessage
{
    [ProtoMember(1)] public byte Channel { get; set; }
    [ProtoMember(2)] public int Count { get; set; }
}

[ProtoContract]
public sealed class ChatLine
{
    [ProtoMember(1)] public long FromPid { get; set; }
    [ProtoMember(2)] public string FromName { get; set; }
    [ProtoMember(3)] public byte Channel { get; set; }
    [ProtoMember(4)] public string Content { get; set; }
    [ProtoMember(5)] public long CreatedAt { get; set; }
}

[ProtoContract]
public sealed class ResChat : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public ChatLine[] Lines { get; set; }
    [ProtoMember(3)] public string Message { get; set; }
}
