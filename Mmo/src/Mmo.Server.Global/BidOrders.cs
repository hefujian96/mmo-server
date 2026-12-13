using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Server.Global;

/// <summary>Trade 在首次投递前保存完整报价和邮件号。Data 在同一笔资产事务中写最终状态。</summary>
public sealed class BidOrders
{
    private readonly string _cs;
    public BidOrders(string cs) => _cs = cs;

    public async Task ReserveAsync(string id, long pid, BidSettlement bid)
    {
        if (pid <= 0 || !AssetMethods.ValidId(id) || bid.AuctionId <= 0 || bid.Price <= 0)
            throw new ArgumentException("Invalid bid intent");
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 2;
        cmd.CommandText = @"INSERT INTO bid_order
(commandId,pid,auctionId,price,previousBidder,previousBid,previousCount,payload,createdAt)
VALUES(@id,@pid,@lot,@price,@who,@prior,@n,@payload,UNIX_TIMESTAMP())";
        var payload = RpcCodec.Serialize(bid);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@lot", bid.AuctionId);
        cmd.Parameters.AddWithValue("@price", bid.Price);
        cmd.Parameters.AddWithValue("@who", bid.PreviousBidder);
        cmd.Parameters.AddWithValue("@prior", bid.PreviousBid);
        cmd.Parameters.AddWithValue("@n", bid.PreviousCount);
        cmd.Parameters.AddWithValue("@payload", payload);
        try { await cmd.ExecuteNonQueryAsync(); }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            cmd.CommandText = "SELECT payload FROM bid_order WHERE commandId=@id AND pid=@pid";
            if (await cmd.ExecuteScalarAsync() is not byte[] old || !old.AsSpan().SequenceEqual(payload))
                throw new InvalidOperationException("Conflicting bid intent", ex);
        }
    }

    // 先查原单。拍品可能在首次提交之后已涨价、到期，甚至被买断。
    public async Task<ResAuctionBid> FindAsync(long pid, string id, ReqAuctionBid request)
    {
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 2;
        cmd.CommandText = @"SELECT b.payload,b.status,a.resultCode FROM bid_order b
LEFT JOIN asset_command a ON a.playerId=b.pid AND a.commandId=b.commandId
WHERE b.pid=@pid AND b.commandId=@id";
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@id", id);
        using var row = await cmd.ExecuteReaderAsync();
        if (!await row.ReadAsync()) return null;
        var bid = RpcCodec.Deserialize<BidSettlement>((byte[])row[0]);
        if (bid.AuctionId != request.AuctionId || bid.Price != request.Price)
            return new ResAuctionBid { Code = 409, AuctionId = request.AuctionId, Message = "订单参数冲突" };
        if (row.GetByte(1) == 0 || row.IsDBNull(2))
            return new ResAuctionBid { Code = 503, AuctionId = bid.AuctionId, Message = "出价结果待核对" };
        int code = row.GetInt32(2);
        return Result(bid, code);
    }

    internal static ResAuctionBid Result(BidSettlement bid, int code)
        => code == 0 ? new ResAuctionBid
        {
            AuctionId = bid.AuctionId, CurBid = bid.Price, EndAt = bid.EndAt,
            MinNext = BidSettlement.Minimum(0, bid.Price), BoughtOut = bid.BuyerMail != null
        } : new ResAuctionBid { Code = code, AuctionId = bid.AuctionId, Message = "竞价未成功" };

    public async Task RecordRetryAsync(string id)
    {
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE bid_order SET attempts=attempts+1 WHERE commandId=@id AND status=0";
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    // 在读取拍品和邮件之前读取未决单，避免先读到旧拍品、再错过刚刚完成的命令。
    public List<(string Id, long Pid, BidSettlement Bid, int Attempts)> LoadPending()
    {
        using var conn = new MySqlConnection(_cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT commandId,pid,payload,attempts FROM bid_order WHERE status=0 ORDER BY createdAt";
        using var rows = cmd.ExecuteReader();
        var pending = new List<(string, long, BidSettlement, int)>();
        while (rows.Read())
            pending.Add((rows.GetString(0), rows.GetInt64(1), RpcCodec.Deserialize<BidSettlement>((byte[])rows[2]), rows.GetInt32(3)));
        return pending;
    }
}
