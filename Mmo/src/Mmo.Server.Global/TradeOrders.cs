using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Server.Global;

internal sealed record TradeOrder(long Pid, string Id, string Kind, byte[] IntentHash, IMessage Request, int? ResultCode = null)
{
    public RpcEscrowReq Listing => Request as RpcEscrowReq;
    public RpcTradeSettlement Settlement => Request as RpcTradeSettlement;
    public long AuctionId => Listing?.AuctionId ?? Settlement.AuctionId;
    public long MailId => Settlement?.Mail?.Id ?? Settlement?.ClaimId ?? 0;
    public long BuyerMailId => Settlement?.BuyerMail?.Id ?? 0;
    public long Amount => Listing?.Price ?? (Kind == "claim" ? Settlement.Coin : -Settlement.Coin);
    public RpcMethod Method => Listing != null ? RpcMethod.EscrowItem : RpcMethod.TradeSettlement;
}

// intentHash 校验客户端意图，payload 包含首次分配的标识和时间戳，恢复不能重新生成。
internal sealed partial class TradeOrders
{
    private readonly string _cs;
    public TradeOrders(string cs) => _cs = cs;
    private const string Select = "SELECT pid,commandId,kind,intentHash,payload,resultCode FROM trade_order ";

    private static TradeOrder Read(MySqlDataReader row)
    {
        var kind = row.GetString(2);
        var payload = (byte[])row[4];
        IMessage request = kind == "sell" ? RpcCodec.Deserialize<RpcEscrowReq>(payload)
            : RpcCodec.Deserialize<RpcTradeSettlement>(payload);
        return new TradeOrder(row.GetInt64(0), row.GetString(1), kind, (byte[])row[3], request,
            row.IsDBNull(5) ? null : row.GetInt32(5));
    }

    public List<TradeOrder> LoadPending()
    {
        using var conn = new MySqlConnection(_cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = Select + "WHERE status=0 ORDER BY createdAt";
        using var rows = cmd.ExecuteReader();
        var orders = new List<TradeOrder>();
        while (rows.Read()) orders.Add(Read(rows));
        return orders;
    }

    public async Task<TradeOrder> FindAsync(long pid, string id)
    {
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 2;
        cmd.CommandText = Select + "WHERE pid=@pid AND commandId=@id";
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@id", id);
        using var row = await cmd.ExecuteReaderAsync();
        return await row.ReadAsync() ? Read(row) : null;
    }

    public async Task ReserveAsync(TradeOrder order)
    {
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 2;
        cmd.CommandText = @"INSERT INTO trade_order
(pid,commandId,kind,intentHash,payload,auctionId,mailId,buyerMailId,amount,createdAt)
VALUES(@pid,@id,@kind,@intent,@payload,@lot,@mail,@buyer,@amount,UNIX_TIMESTAMP())";
        var payload = RpcCodec.Serialize(order.Request);
        cmd.Parameters.AddWithValue("@pid", order.Pid);
        cmd.Parameters.AddWithValue("@id", order.Id);
        cmd.Parameters.AddWithValue("@kind", order.Kind);
        cmd.Parameters.AddWithValue("@intent", order.IntentHash);
        cmd.Parameters.AddWithValue("@payload", payload);
        cmd.Parameters.AddWithValue("@lot", order.AuctionId);
        cmd.Parameters.AddWithValue("@mail", order.MailId);
        cmd.Parameters.AddWithValue("@buyer", order.BuyerMailId);
        cmd.Parameters.AddWithValue("@amount", order.Amount);
        try { await cmd.ExecuteNonQueryAsync(); }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            // INSERT 回包不明时只允许原样核对，不能覆盖已受理的操作。
            cmd.CommandText = @"SELECT 1 FROM trade_order WHERE pid=@pid AND commandId=@id
AND kind=@kind AND intentHash=@intent AND payload=@payload";
            if (await cmd.ExecuteScalarAsync() == null) throw new InvalidOperationException("Trade intent conflict", ex);
        }
    }
}
