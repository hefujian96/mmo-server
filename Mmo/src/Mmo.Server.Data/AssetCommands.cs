using System;
using System.Threading.Tasks;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using MySqlConnector;
using ProtoBuf;

namespace Mmo.Server.Data;

[ProtoContract]
public sealed class AssetBatchWire : IMessage
{
    [ProtoMember(1)] public AssetReceipt Receipt { get; set; }
    [ProtoMember(2)] public DataChangeWire[] Changes { get; set; } = Array.Empty<DataChangeWire>();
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

        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var tx = await conn.BeginTransactionAsync();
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
        try { await cmd.ExecuteNonQueryAsync(); }
        catch (MySqlException e) when (e.Number == 1062)
        {
            // 只在命令主键冲突时回放。物品或业务单据的唯一键冲突必须回滚。
            await tx.RollbackAsync();
            return await ReadAsync(conn, r.PlayerId, r.CommandId)
                ?? throw new InvalidOperationException("Missing asset receipt");
        }

        // 同一版本只允许一个新命令提交，包括已经裁决的业务拒绝。
        cmd.CommandText = "UPDATE player SET assetVersion=@version WHERE id=@pid AND assetVersion=@expected";
        cmd.Parameters.AddWithValue("@expected", r.Version - 1);
        if (await cmd.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException($"Asset version conflict pid={r.PlayerId}");

        var changes = Array.ConvertAll(batch.Changes, DataWireConvert.FromWire);
        if (Apply(conn, tx, changes, r.CommandId) != changes.Length) throw new InvalidOperationException("Incomplete asset batch");
        await tx.CommitAsync();
        return r;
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
        cmd.CommandText = @"SELECT method,requestHash,resultCode,resultPayload,assetVersion
FROM asset_command WHERE playerId=@pid AND commandId=@id";
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new AssetReceipt
        {
            PlayerId = pid, CommandId = id, Method = reader.GetInt32(0),
            RequestHash = (byte[])reader[1], Code = reader.GetInt32(2),
            Result = (byte[])reader[3], Version = reader.GetInt64(4), Replay = true
        };
    }
}
