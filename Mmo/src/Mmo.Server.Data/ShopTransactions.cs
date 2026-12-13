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
    // 调用时已通过 assetVersion 更新持有玩家行锁。所有商城写入都遵循相同的加锁顺序。
    private static async Task CommitPurchaseAsync(MySqlConnection conn, MySqlTransaction tx, AssetBatchWire batch)
    {
        var r = batch.Receipt;
        var q = batch.Purchase;
        if (q == null || !SHA256.HashData(RpcCodec.Serialize(q)).AsSpan().SequenceEqual(r.RequestHash))
            throw new InvalidOperationException("Missing or changed shop quote");

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@pid", r.PlayerId);
        cmd.Parameters.AddWithValue("@tid", q.Tid);
        cmd.Parameters.AddWithValue("@id", r.CommandId);
        var now = DateTimeOffset.Now;
        if (q.DailyLimit > 0)
        {
            cmd.CommandText = @"SELECT COALESCE(SUM(num),0) FROM shop_order
WHERE pid=@pid AND tid=@tid AND createdAt>=@start AND createdAt<@end";
            cmd.Parameters.AddWithValue("@start", new DateTimeOffset(now.LocalDateTime.Date).ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("@end", new DateTimeOffset(now.LocalDateTime.Date.AddDays(1)).ToUnixTimeSeconds());
            long bought = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            if (bought + q.Quantity > q.DailyLimit)
            {
                // 业务拒绝也必须能回放。外层看到 Code 非零后丢弃候选变更。
                await RejectAsync(conn, tx, r, ErrorCode.InvalidParam, new ResShopBuy
                {
                    Code = ErrorCode.InvalidParam, Tid = q.Tid, Message = $"超过每日限购（{bought}/{q.DailyLimit}）"
                });
                return;
            }
        }

        cmd.CommandText = @"INSERT INTO shop_order(pid,tid,num,cost,trace,createdAt,commandId,delivered)
VALUES(@pid,@tid,@quantity,@cost,@trace,@now,@id,@delivered)";
        cmd.Parameters.AddWithValue("@delivered", checked(q.Quantity * q.Units));
        cmd.Parameters.AddWithValue("@quantity", q.Quantity);
        cmd.Parameters.AddWithValue("@cost", (long)q.Price * q.Quantity);
        cmd.Parameters.AddWithValue("@trace", Truncate(batch.Trace, 64));
        cmd.Parameters.AddWithValue("@now", now.ToUnixTimeSeconds());
        await cmd.ExecuteNonQueryAsync();
    }
}
