using System;
using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

/// <summary>竞拍服务预留一版拍品，Data 对照数据库旧值后才能扣款、生成退款和成交邮件。</summary>
[ProtoContract]
public sealed class BidSettlement : IMessage
{
    [ProtoMember(1)] public long AuctionId { get; set; }
    [ProtoMember(2)] public int PreviousCount { get; set; }
    [ProtoMember(3)] public long PreviousBid { get; set; }
    [ProtoMember(4)] public long PreviousBidder { get; set; }
    [ProtoMember(5)] public long Price { get; set; }
    [ProtoMember(6)] public TradeMailWrite SellerMail { get; set; }
    [ProtoMember(7)] public TradeMailWrite BuyerMail { get; set; }

    [ProtoMember(8)] public long EndAt { get; set; }

    public string RefundId => $"rw-outbid-{AuctionId}-{PreviousCount}";
    public RpcGrantRewardReq Refund => new() { Coin = PreviousBid, Reason = "auction_outbid" };
    public static long Minimum(long start, long current)
    {
        long increment = Math.Max(1, current / 20);
        return Math.Max(start, current > long.MaxValue - increment ? long.MaxValue : current + increment);
    }
}
