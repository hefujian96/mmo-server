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
    // 与扣券、物品流水、命令回执同一事务。并发解锁由 player_life 主键裁决。
    private static async Task RedeemTicketAsync(MySqlConnection conn, MySqlTransaction tx, AssetBatchWire batch)
    {
        var r = batch.Receipt;
        var ticket = batch.Ticket;
        if (ticket == null || !SHA256.HashData(RpcCodec.Serialize(ticket)).AsSpan().SequenceEqual(r.RequestHash))
            throw new InvalidOperationException("Missing or changed ticket");

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT INTO player_life(pid,kind,itemId,equipped,since,commandId,ticketTid)
VALUES(@pid,@kind,@item,0,UNIX_TIMESTAMP(),@id,@tid)";
        cmd.Parameters.AddWithValue("@pid", r.PlayerId);
        cmd.Parameters.AddWithValue("@kind", ticket.Kind);
        cmd.Parameters.AddWithValue("@item", ticket.ItemId);
        cmd.Parameters.AddWithValue("@id", r.CommandId);
        cmd.Parameters.AddWithValue("@tid", ticket.TicketTid);
        try { await cmd.ExecuteNonQueryAsync(); }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            // 已拥有的条目不扣第二张券，保留本次拒绝的可回放收据。
            await RejectAsync(conn, tx, r, ErrorCode.InvalidState, new RpcAck { Code = ErrorCode.InvalidState });
        }
    }
}
