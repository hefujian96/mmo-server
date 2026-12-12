using System;
using System.Buffers.Binary;
using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

/// <summary>mail.attachment 的版本化编码。空附件仍写 NULL，兼容历史空信。</summary>
public readonly record struct MailAttachment(long Coin, int Tid, int Num, long InstanceId)
{
    public byte[] Encode()
    {
        if (this == default) return null;
        var bytes = new byte[25];
        bytes[0] = 1;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), Coin);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(9), Tid);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(13), Num);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(17), InstanceId);
        return bytes;
    }

    public static MailAttachment Decode(byte[] bytes)
    {
        if (bytes == null) return default;
        if (bytes.Length != 25 || bytes[0] != 1)
            throw new FormatException("Unsupported mail attachment");
        return new MailAttachment(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(1)),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(9)),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(13)),
            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(17)));
    }
}

[ProtoContract]
public sealed class TradeMailWrite
{
    [ProtoMember(1)] public long Id { get; set; }
    [ProtoMember(2)] public long ToPid { get; set; }
    [ProtoMember(3)] public long FromPid { get; set; }
    [ProtoMember(4)] public string Title { get; set; } = "";
    [ProtoMember(5)] public string Content { get; set; } = "";
    [ProtoMember(6)] public long CreatedAt { get; set; }
    [ProtoMember(7)] public long ExpireAt { get; set; }
    [ProtoMember(8)] public byte[] Attachment { get; set; }
}

/// <summary>Trade 提出结算，Base 校验资产，Data 在同一事务内更新单据和资产。</summary>
[ProtoContract]
public sealed class RpcTradeSettlement : IMessage
{
    [ProtoMember(1)] public long AuctionId { get; set; }
    [ProtoMember(2)] public long ClaimId { get; set; }
    [ProtoMember(3)] public long Coin { get; set; }
    [ProtoMember(4)] public int Tid { get; set; }
    [ProtoMember(5)] public int Num { get; set; }
    [ProtoMember(6)] public long InstanceId { get; set; }
    [ProtoMember(7)] public TradeMailWrite Mail { get; set; }
    [ProtoMember(8)] public TradeMailWrite BuyerMail { get; set; }

    public string Reason => AuctionId > 0 ? "auction_buy" : ClaimId > 0 ? "mail_claim" : "mail_send";

    public bool ValidFor(long pid)
    {
        if (pid <= 0 || AuctionId < 0 || ClaimId < 0) return false;
        if (ClaimId > 0)
            return AuctionId == 0 && Mail == null && BuyerMail == null && Coin >= 0 &&
                   ((Tid == 0 && Num == 0) || (Tid > 0 && Num > 0));
        if (Mail == null || Mail.ToPid <= 0 || Coin > 0 || Coin == long.MinValue || Tid != 0 || Num != 0)
            return false;
        var attachment = MailAttachment.Decode(Mail.Attachment);
        if (AuctionId == 0)
            return Mail.FromPid == pid && BuyerMail == null && attachment == new MailAttachment(-Coin, 0, 0, 0);

        if (Coin == 0 || Mail.ToPid == pid || BuyerMail == null || BuyerMail.ToPid != pid ||
            BuyerMail.FromPid != Mail.ToPid || Mail.FromPid != 0) return false;
        var item = MailAttachment.Decode(BuyerMail.Attachment);
        return item.Coin == 0 && item.Tid > 0 && item.Num > 0 && item.InstanceId > 0 &&
               attachment == new MailAttachment(SellerIncome(-Coin), 0, 0, 0);
    }

    public static long SellerIncome(long price) => price - price / 20;
}
