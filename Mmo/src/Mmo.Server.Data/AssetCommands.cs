using System;
using System.Threading.Tasks;
using System.Security.Cryptography;
using Mmo.Shared.Protocol;
using Mmo.Game.Items;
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
    [ProtoIgnore] public int TimeoutMs { get; set; }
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

    // 收据冲突仍先回放。仅成功的普通正向金币命令允许合并玩家行更新。
    private static bool CanFuseCoin(AssetBatchWire batch)
    {
        var r = batch.Receipt;
        if ((RpcMethod)r.Method != RpcMethod.AddCoin || r.Code != 0 || batch.Changes.Length != 2 ||
            batch.Bid != null || batch.Purchase != null || batch.Ticket != null ||
            r.CommandId.StartsWith("rw-", StringComparison.Ordinal) ||
            r.CommandId.StartsWith("trd-", StringComparison.Ordinal) ||
            r.CommandId.StartsWith("mc-", StringComparison.Ordinal)) return false;

        var update = batch.Changes[0];
        var entry = batch.Changes[1];
        var log = entry.Log;
        if (update.Kind != (byte)DataChangeKind.UpsertPlayer || entry.Kind != (byte)DataChangeKind.AppendLog ||
            log == null || log.DeltaCoin <= 0) return false;
        if (update.Player == null || update.Player.PlayerId != r.PlayerId || update.Key != r.PlayerId ||
            entry.Key != r.PlayerId || log.PlayerId != r.PlayerId || log.Op != (byte)AssetOp.Gain ||
            log.InstanceId != 0 || log.Tid != 0 || log.DeltaNum != 0 ||
            update.ExpectedCoin is not long previous || previous < 0 ||
            log.DeltaCoin > long.MaxValue - previous || update.Player.Coin != previous + log.DeltaCoin)
            throw new InvalidOperationException("Invalid coin mutation");

        bool Matches(string reason) => SHA256.HashData(RpcCodec.Serialize(
            new RpcAddCoinReq { Delta = log.DeltaCoin, Reason = reason })).AsSpan().SequenceEqual(r.RequestHash);
        // Base 在缺省 reason 时填入 rpc_coin，收据仍使用原始请求的哈希。
        if (!Matches(log.Reason) && !(log.Reason == "rpc_coin" && Matches("")))
            throw new InvalidOperationException("Coin request hash mismatch");
        return true;
    }

    private static void PrepareCoinUpdate(MySqlCommand cmd, DataChangeWire update, LogWire log)
    {
        var p = update.Player;
        cmd.CommandText = @"UPDATE player
SET assetVersion=@version,ucoin=@coin,hp=@hp,maxHp=@mhp,mp=@mp,maxMp=@mmp,updatedAt=UNIX_TIMESTAMP()
WHERE id=@pid AND assetVersion=@expected AND ucoin=@old;
INSERT INTO item_log(commandId,entryNo,traceId,playerId,op,instanceId,tid,deltaNum,deltaCoin,reason,createdAt)
SELECT @id,1,@tr,@pid,@op,0,0,0,@dc,@rs,@t WHERE ROW_COUNT()=1";
        cmd.Parameters.AddWithValue("@tr", Truncate(log.TraceId, 32));
        cmd.Parameters.AddWithValue("@op", log.Op);
        cmd.Parameters.AddWithValue("@dc", log.DeltaCoin);
        cmd.Parameters.AddWithValue("@rs", Truncate(log.Reason, 64));
        cmd.Parameters.AddWithValue("@t", log.CreatedAt);
        cmd.Parameters.AddWithValue("@old", update.ExpectedCoin.Value);
        cmd.Parameters.AddWithValue("@coin", p.Coin);
        cmd.Parameters.AddWithValue("@hp", p.Hp);
        cmd.Parameters.AddWithValue("@mhp", p.MaxHp);
        cmd.Parameters.AddWithValue("@mp", p.Mp);
        cmd.Parameters.AddWithValue("@mmp", p.MaxMp);
    }

    private readonly bool _fuseCoin = Environment.GetEnvironmentVariable("MMO_COIN_FUSED") != "0";
    private long _fusedCoins;
    public long FusedCoins => System.Threading.Interlocked.Read(ref _fusedCoins);

    private async Task<AssetReceipt> ApplyAssetAsync(MySqlConnection conn, MySqlTransaction tx,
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
        bool fused = _fuseCoin && CanFuseCoin(batch);
        // 两个单行语句一次发送。余额或版本冲突时不插入流水，整笔回滚。
        if (fused) PrepareCoinUpdate(cmd, batch.Changes[0], batch.Changes[1].Log);
        else cmd.CommandText = "UPDATE player SET assetVersion=@version WHERE id=@pid AND assetVersion=@expected";
        cmd.Parameters.AddWithValue("@expected", r.Version - 1);
        using (perf?.Measure(PerfStats.Stage.Version))
            if (await cmd.ExecuteNonQueryAsync() != (fused ? 2 : 1))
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
            var changes = !fused && r.Code == 0 ? Array.ConvertAll(batch.Changes, DataWireConvert.FromWire) : Array.Empty<DataChange>();
            if (Apply(conn, tx, changes, r.CommandId) != changes.Length) throw new InvalidOperationException("Incomplete asset batch");
        }
        using (perf?.Measure(PerfStats.Stage.Commit)) await tx.CommitAsync();
        if (fused) System.Threading.Interlocked.Increment(ref _fusedCoins);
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
