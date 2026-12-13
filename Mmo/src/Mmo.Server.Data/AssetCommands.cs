using System;
using System.Threading.Tasks;
using System.Security.Cryptography;
using Mmo.Shared.Protocol;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;
using ProtoBuf;

namespace Mmo.Server.Data;

[ProtoContract]
public sealed class AssetBatchWire : IMessage
{
    [ProtoMember(1)] public AssetReceipt Receipt { get; set; }
    [ProtoMember(2)] public DataChangeWire[] Changes { get; set; } = Array.Empty<DataChangeWire>();
    [ProtoMember(3)] public RpcShopPurchase Purchase { get; set; }
    [ProtoMember(4)] public string Trace { get; set; } = "";
    [ProtoMember(5)] public BidSettlement Bid { get; set; }
    [ProtoMember(6)] public RpcRedeemTicket Ticket { get; set; }
}

public interface IAssetWriter
{
    Task<AssetReceipt> SubmitAsync(AssetBatchWire batch);
}

public sealed partial class MySqlDataWriter : IAssetWriter
{
    public async Task<AssetReceipt> SubmitAsync(AssetBatchWire batch)
    {
        var r = batch.Receipt;
        if (r.PlayerId <= 0 || r.Version <= 0 || !AssetMethods.ValidId(r.CommandId)
            || !AssetMethods.IsMutation((RpcMethod)r.Method) || r.RequestHash.Length != 32
            || r.Replay || (r.Code != 0 && batch.Changes.Length != 0))
            throw new ArgumentException("Invalid asset command");

        var perf = PerfStats.For("mysql", "asset", (RpcMethod)r.Method);
        try
        {
            using var conn = new MySqlConnection(_cs);
            using (perf?.Measure(PerfStats.Stage.Open)) await conn.OpenAsync();
            MySqlTransaction transaction;
            using (perf?.Measure(PerfStats.Stage.Begin)) transaction = await conn.BeginTransactionAsync();
            using var tx = transaction;
            AssetReceipt result;
            try { result = await ApplyAssetAsync(conn, tx, batch, perf); }
            catch
            {
                if (tx.Connection != null)
                {
                    try { using (perf?.Measure(PerfStats.Stage.Rollback)) await tx.RollbackAsync(); }
                    catch (Exception) { /* 保留最初的写入或提交异常 */ }
                }
                throw;
            }
            perf?.Finish(0);
            return result;
        }
        catch { perf?.Finish(500); throw; }
    }

    private static async Task<AssetReceipt> ApplyAssetAsync(MySqlConnection conn, MySqlTransaction tx,
        AssetBatchWire batch, PerfStats.Series perf)
    {
        var r = batch.Receipt;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT INTO asset_command
(playerId,commandId,method,requestHash,resultCode,resultPayload,assetVersion,createdAt)
VALUES (@pid,@id,@method,@hash,@code,@payload,@version,UNIX_TIMESTAMP())";
        cmd.Parameters.AddWithValue("@pid", r.PlayerId);
        cmd.Parameters.AddWithValue("@id", r.CommandId);
        cmd.Parameters.AddWithValue("@method", r.Method);
        cmd.Parameters.AddWithValue("@hash", r.RequestHash);
        cmd.Parameters.AddWithValue("@code", r.Code);
        cmd.Parameters.AddWithValue("@payload", r.Result);
        cmd.Parameters.AddWithValue("@version", r.Version);
        try { using (perf?.Measure(PerfStats.Stage.Receipt)) await cmd.ExecuteNonQueryAsync(); }
        catch (MySqlException e) when (e.Number == 1062)
        {
            // 只在命令主键冲突时回放。物品或业务单据的唯一键冲突必须回滚。
            using (perf?.Measure(PerfStats.Stage.Rollback)) await tx.RollbackAsync();
            return await ReadAsync(conn, r.PlayerId, r.CommandId)
                ?? throw new InvalidOperationException("Missing asset receipt");
        }

        // 同一版本只允许一个新命令提交，包括已经裁决的业务拒绝。
        cmd.CommandText = "UPDATE player SET assetVersion=@version WHERE id=@pid AND assetVersion=@expected";
        cmd.Parameters.AddWithValue("@expected", r.Version - 1);
        using (perf?.Measure(PerfStats.Stage.Version))
            if (await cmd.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException($"Asset version conflict pid={r.PlayerId}");

        using (perf?.Measure(PerfStats.Stage.Apply))
        {
            if (r.CommandId.StartsWith("rw-", StringComparison.Ordinal))
                await RewardOrders.CompleteAsync(conn, tx, r);
            if ((RpcMethod)r.Method == RpcMethod.RedeemTicket && r.Code == 0)
                await RedeemTicketAsync(conn, tx, batch);
            if (r.CommandId.StartsWith("trd-", StringComparison.Ordinal) || r.CommandId.StartsWith("mc-", StringComparison.Ordinal))
                await CompleteTradeAsync(conn, tx, batch);
            if ((RpcMethod)r.Method == RpcMethod.CommitBid)
                await CompleteBidAsync(conn, tx, batch);
            if ((RpcMethod)r.Method == RpcMethod.ShopPurchase && r.Code == 0)
                await CommitPurchaseAsync(conn, tx, batch);
            var changes = r.Code == 0 ? Array.ConvertAll(batch.Changes, DataWireConvert.FromWire) : Array.Empty<DataChange>();
            if (Apply(conn, tx, changes, r.CommandId) != changes.Length) throw new InvalidOperationException("Incomplete asset batch");
        }
        using (perf?.Measure(PerfStats.Stage.Commit)) await tx.CommitAsync();
        return r;
    }

    // 在业务表的条件检查失败后提交明确的拒绝收据，外层不会应用本次资产草稿。
    private static async Task RejectAsync(MySqlConnection conn, MySqlTransaction tx, AssetReceipt r,
        int code, IMessage reply)
    {
        r.Code = code;
        r.Result = RpcCodec.Serialize(reply);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"UPDATE asset_command SET resultCode=@code,resultPayload=@reply
WHERE playerId=@pid AND commandId=@id";
        cmd.Parameters.AddWithValue("@pid", r.PlayerId);
        cmd.Parameters.AddWithValue("@id", r.CommandId);
        cmd.Parameters.AddWithValue("@code", code);
        cmd.Parameters.AddWithValue("@reply", r.Result);
        if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Missing asset receipt");
    }

    internal static async Task<AssetReceipt> FindCommandAsync(string cs, long pid, string id)
    {
        using var conn = new MySqlConnection(cs);
        await conn.OpenAsync();
        return await ReadAsync(conn, pid, id);
    }

    private static async Task<AssetReceipt> ReadAsync(MySqlConnection conn, long pid, string id)
    {
        using var cmd = conn.CreateCommand();
        // 用同一个语句快照读取正文和摘要，防止在线还原与查单交错。未归档的订单不读取冷表。
        cmd.CommandText = @"SELECT method,requestHash,resultCode,
IF(a.archiveHash IS NULL,a.resultPayload,(SELECT h.resultPayload FROM asset_payload_archive h
    WHERE h.playerId=a.playerId AND h.commandId=a.commandId)),assetVersion,archiveHash
FROM asset_command a WHERE a.playerId=@pid AND a.commandId=@id";
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        if (reader.IsDBNull(3)) throw new InvalidOperationException("Missing archived asset receipt");
        var payload = (byte[])reader[3];
        if (!reader.IsDBNull(5) && !SHA256.HashData(payload).AsSpan().SequenceEqual((byte[])reader[5]))
            throw new InvalidOperationException("Archived asset receipt checksum mismatch");
        return new AssetReceipt
        {
            PlayerId = pid, CommandId = id, Method = reader.GetInt32(0),
            RequestHash = (byte[])reader[1], Code = reader.GetInt32(2),
            Result = payload, Version = reader.GetInt64(4), Replay = true
        };
    }
}
