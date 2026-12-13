using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Server.Data;

public sealed partial class MySqlDataWriter
{
    private static async Task CommitBidAsync(MySqlConnection conn, MySqlTransaction tx, AssetBatchWire batch)
    {
        var r = batch.Receipt;
        var b = batch.Bid;
        if (b == null || !SHA256.HashData(RpcCodec.Serialize(b)).AsSpan().SequenceEqual(r.RequestHash))
            throw new InvalidOperationException("Missing or changed bid");

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@id", b.AuctionId);
        cmd.Parameters.AddWithValue("@pid", r.PlayerId);
        cmd.Parameters.AddWithValue("@count", b.PreviousCount);
        cmd.Parameters.AddWithValue("@prev", b.PreviousBid);
        cmd.Parameters.AddWithValue("@bidder", b.PreviousBidder);
        cmd.CommandText = @"SELECT price,buyoutPrice,sellerPid,instanceId,tid,num FROM auction
WHERE id=@id AND sellerPid<>@pid AND mode=1 AND status=0 AND expireAt>UNIX_TIMESTAMP()
AND bidCount=@count AND curBid=@prev AND curBidder=@bidder FOR UPDATE";
        bool sold;
        using (var row = await cmd.ExecuteReaderAsync())
        {
            if (!await row.ReadAsync() || b.Price <= b.PreviousBid ||
                b.Price < BidSettlement.Minimum(row.GetInt64(0), b.PreviousBid))
            {
                // 过期或被其他出价抢先是确定的业务结果。结束读游标后在同一事务写回拒绝。
                await row.CloseAsync();
                await RejectAsync(conn, tx, r, ErrorCode.AuctionSold, new RpcAck { Code = ErrorCode.AuctionSold });
                return;
            }
            sold = row.GetInt64(1) > 0 && b.Price >= row.GetInt64(1);
            if (sold)
            {
                var sale = new RpcTradeSettlement { AuctionId = b.AuctionId, Coin = -b.Price,
                    Mail = b.SellerMail, BuyerMail = b.BuyerMail };
                if (!sale.ValidFor(r.PlayerId) || sale.Mail.ToPid != row.GetInt64(2) ||
                    MailAttachment.Decode(sale.BuyerMail.Attachment) !=
                    new MailAttachment(0, row.GetInt32(4), row.GetInt32(5), row.GetInt64(3)))
                    throw new InvalidOperationException("Invalid buyout delivery");
            }
            else if (b.BuyerMail != null || b.SellerMail != null) throw new InvalidOperationException("Unexpected bid mail");
        }

        cmd.CommandText = @"UPDATE auction SET status=@sold,curBid=@price,curBidder=@pid,bidCount=bidCount+1,
buyerPid=IF(@sold=1,@pid,0) WHERE id=@id";
        cmd.Parameters.AddWithValue("@sold", sold ? 1 : 0);
        cmd.Parameters.AddWithValue("@price", b.Price);
        if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Auction update failed");

        if (b.PreviousBidder > 0 && b.PreviousBid > 0)
            RewardOrders.Insert(conn, tx, b.PreviousBidder, b.RefundId, b.Refund, commandId: b.RefundId);
        if (sold)
        {
            InsertMail(cmd, b.SellerMail);
            InsertMail(cmd, b.BuyerMail);
        }
    }
}
