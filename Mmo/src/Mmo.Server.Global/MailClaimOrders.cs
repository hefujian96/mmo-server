using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Server.Global;

internal sealed record ClaimBatch(long MailId, TradeOrder[] Entries);

internal sealed partial class TradeOrders
{
    public async Task<ClaimBatch> FindClaimAsync(long pid, string orderId)
    {
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 2;
        cmd.CommandText = @"SELECT t.pid,t.commandId,t.kind,t.intentHash,t.payload,t.resultCode,b.mailId,b.expected
FROM mail_claim_batch b LEFT JOIN trade_order t ON t.pid=b.pid AND t.claimOrderId=b.orderId
WHERE b.pid=@pid AND b.orderId=@id ORDER BY t.mailId DESC";
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@id", orderId);
        using var rows = await cmd.ExecuteReaderAsync();
        if (!await rows.ReadAsync()) return null;
        long mailId = rows.GetInt64(6);
        int expected = rows.GetByte(7);
        var entries = new List<TradeOrder>(expected);
        do
        {
            if (!rows.IsDBNull(0)) entries.Add(Read(rows));
        } while (await rows.ReadAsync());
        if (entries.Count != expected || expected > 50 ||
            (mailId != 0 && (expected != 1 || entries[0].MailId != mailId)))
            throw new InvalidOperationException("Missing mail claim entries");
        return new ClaimBatch(mailId, entries.ToArray());
    }

    // 批次头和最多 50 封附件快照同时提交。空批次也要保存，重放不能吞掉后来收到的信。
    public async Task<ClaimBatch> ReserveClaimAsync(long pid, string orderId, long mailId, Mail[] mails)
    {
        if (mails.Length > 50 || (mailId != 0 && (mails.Length != 1 || mails[0].Id != mailId)))
            throw new ArgumentException("Invalid mail claim batch");
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var tx = await conn.BeginTransactionAsync();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 2;
        cmd.CommandText = @"INSERT INTO mail_claim_batch(pid,orderId,mailId,expected,createdAt)
VALUES(@pid,@id,@mail,@count,UNIX_TIMESTAMP())";
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@id", orderId);
        cmd.Parameters.AddWithValue("@mail", mailId);
        cmd.Parameters.AddWithValue("@count", mails.Length);
        try { await cmd.ExecuteNonQueryAsync(); }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            await tx.RollbackAsync();
            await conn.CloseAsync();
            return await FindClaimAsync(pid, orderId) ?? throw new InvalidOperationException("Missing claim batch", ex);
        }

        var entries = new TradeOrder[mails.Length];
        if (mails.Length > 0)
        {
            var sql = new StringBuilder(@"INSERT INTO trade_order
(pid,commandId,kind,intentHash,payload,auctionId,mailId,buyerMailId,amount,claimOrderId,createdAt) VALUES ");
            for (int i = 0; i < mails.Length; ++i)
            {
                var m = mails[i];
                if (m.ToPid != pid || m.Id <= 0) throw new InvalidOperationException("Invalid claim owner");
                var req = new RpcTradeSettlement { ClaimId = m.Id, Coin = m.Coin, Tid = m.ItemTid,
                    Num = m.ItemNum, InstanceId = m.InstanceId };
                var payload = RpcCodec.Serialize(req);
                string id = "mc-" + Guid.NewGuid().ToString("N");
                entries[i] = new TradeOrder(pid, id, "claim", SHA256.HashData(payload), req);
                if (i > 0) sql.Append(',');
                sql.Append($"(@pid,@c{i},'claim',@h{i},@p{i},0,@m{i},0,@a{i},@id,UNIX_TIMESTAMP())");
                cmd.Parameters.AddWithValue($"@c{i}", id);
                cmd.Parameters.AddWithValue($"@h{i}", entries[i].IntentHash);
                cmd.Parameters.AddWithValue($"@p{i}", payload);
                cmd.Parameters.AddWithValue($"@m{i}", m.Id);
                cmd.Parameters.AddWithValue($"@a{i}", m.Coin);
            }
            cmd.CommandText = sql.ToString();
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        return new ClaimBatch(mailId, entries);
    }
}
