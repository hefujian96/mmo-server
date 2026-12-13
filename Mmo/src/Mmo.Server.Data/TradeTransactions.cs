using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Server.Data;

public sealed partial class MySqlDataWriter
{
    // 已持久化的原单决定拍品、邮件编号与报价。拒绝也必须与收据在同一事务内终结。
    private static async Task CompleteTradeAsync(MySqlConnection conn, MySqlTransaction tx, AssetBatchWire batch)
    {
        var r = batch.Receipt;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@pid", r.PlayerId);
        cmd.Parameters.AddWithValue("@cmd", r.CommandId);
        cmd.CommandText = @"SELECT kind,payload FROM trade_order
WHERE pid=@pid AND commandId=@cmd AND status=0 FOR UPDATE";
        string kind;
        byte[] payload;
        using (var row = await cmd.ExecuteReaderAsync())
        {
            if (!await row.ReadAsync()) throw new InvalidOperationException("Missing trade order");
            kind = row.GetString(0);
            payload = (byte[])row[1];
        }
        var method = kind == "sell" ? RpcMethod.EscrowItem : RpcMethod.TradeSettlement;
        if (r.Method != (int)method || !SHA256.HashData(payload).AsSpan().SequenceEqual(r.RequestHash))
            throw new InvalidOperationException("Trade payload conflict");

        if (r.Code == 0 && kind == "sell")
        {
            var listing = RpcCodec.Deserialize<RpcEscrowReq>(payload);
            var item = RpcCodec.Deserialize<RpcEscrowResp>(r.Result);
            var log = batch.Changes.Single(c => c.Kind == (byte)DataChangeKind.AppendLog).Log;
            if (listing.AuctionId <= 0 || listing.Price <= 0 || item.Tid <= 0 || item.Num <= 0 ||
                batch.Changes.Length != 2 || log.PlayerId != r.PlayerId || log.InstanceId != listing.InstanceId ||
                log.Tid != item.Tid || log.DeltaNum != -item.Num ||
                !batch.Changes.Any(c => c.Kind == (byte)DataChangeKind.DeleteItem && c.Key == listing.InstanceId))
                throw new InvalidOperationException("Inconsistent escrow draft");
            cmd.CommandText = @"SELECT id FROM item_instance
WHERE id=@item AND ownerId=@pid AND tid=@tid AND num=@num FOR UPDATE";
            cmd.Parameters.AddWithValue("@item", listing.InstanceId);
            cmd.Parameters.AddWithValue("@tid", item.Tid);
            cmd.Parameters.AddWithValue("@num", item.Num);
            if (await cmd.ExecuteScalarAsync() == null) throw new InvalidOperationException("Escrow item conflict");
            cmd.CommandText = @"INSERT INTO auction
(id,sellerPid,instanceId,tid,num,price,itemBucket,status,expireAt,createdAt,mode,buyoutPrice,curBid,curBidder,bidCount)
VALUES (@lot,@pid,@item,@tid,@num,@price,@bucket,0,@expiry,UNIX_TIMESTAMP(),@mode,@buyout,0,0,0)";
            cmd.Parameters.AddWithValue("@lot", listing.AuctionId);
            cmd.Parameters.AddWithValue("@price", listing.Price);
            cmd.Parameters.AddWithValue("@bucket", item.Tid % 16);
            cmd.Parameters.AddWithValue("@expiry", listing.ExpireAt);
            cmd.Parameters.AddWithValue("@mode", listing.Mode);
            cmd.Parameters.AddWithValue("@buyout", listing.BuyoutPrice);
            await cmd.ExecuteNonQueryAsync();
        }
        else if (r.Code == 0)
        {
            var change = batch.Changes.Single(c => c.Kind == (byte)DataChangeKind.TradeSettlement);
            var op = change.Settlement;
            if (change.Key != r.PlayerId || !op.ValidFor(r.PlayerId) || (op.ClaimId > 0) != (kind == "claim") ||
                (op.AuctionId > 0) != (kind == "buy") || !RpcCodec.Serialize(op).AsSpan().SequenceEqual(payload))
                throw new InvalidOperationException("Inconsistent trade draft");
            if (kind == "claim")
            {
                // 两个不同批次可能同时包含同一封信。失败方也要终结原单，不能无限重试。
                cmd.CommandText = @"SELECT status,expireAt>0 AND expireAt<=UNIX_TIMESTAMP(),attachment <=> @attachment
FROM mail WHERE id=@mail AND toPid=@pid FOR UPDATE";
                cmd.Parameters.AddWithValue("@mail", op.ClaimId);
                cmd.Parameters.AddWithValue("@attachment", new MailAttachment(op.Coin, op.Tid, op.Num, op.InstanceId).Encode());
                int code;
                using (var row = await cmd.ExecuteReaderAsync())
                {
                    if (!await row.ReadAsync() || row.GetBoolean(1)) code = ErrorCode.NotFound;
                    else if (row.GetByte(0) == 2) code = ErrorCode.MailAlreadyClaimed;
                    else if (!row.GetBoolean(2)) throw new InvalidOperationException("Mail attachment conflict");
                    else code = 0;
                }
                if (code != 0) await RejectAsync(conn, tx, r, code, new RpcAck { Code = code });
            }
            else if (kind == "buy")
            {
                // 长时间宕机后拍品可能已到期，明确拒绝才能解开结算占位。
                cmd.CommandText = @"SELECT id FROM auction WHERE id=@lot AND mode=0 AND status=0
AND expireAt>UNIX_TIMESTAMP() FOR UPDATE";
                cmd.Parameters.AddWithValue("@lot", op.AuctionId);
                if (await cmd.ExecuteScalarAsync() == null)
                    await RejectAsync(conn, tx, r, ErrorCode.AuctionSold, new RpcAck { Code = ErrorCode.AuctionSold });
            }
        }
        cmd.CommandText = @"UPDATE trade_order SET status=@status,resultCode=@code,finishedAt=UNIX_TIMESTAMP()
WHERE pid=@pid AND commandId=@cmd AND status=0";
        cmd.Parameters.AddWithValue("@status", r.Code == 0 ? 1 : 2);
        cmd.Parameters.AddWithValue("@code", r.Code);
        if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Trade order conflict");
    }
}
