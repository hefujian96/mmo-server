using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Server.Data;

/// <summary>持久化奖励意图。业务资格在 Data 事务内消费，超时只查单，不撤销资格。</summary>
public sealed record RewardOrder(long PlayerId, string CommandId, RpcGrantRewardReq Request, bool Recovered)
{
    public async Task<int?> DeliverAsync(string trace)
    {
        var op = RpcCodec.MakeOpId(PlayerId, 0, trace);
        var result = await RpcClient.For("base").SubmitAsync(RpcMethod.GrantReward, Request, op, CommandId, Recovered);
        if (result.Code != 0)
        {
            Log.Warn($"[reward] 待确认 pid={PlayerId} cmd={CommandId} rpc={result.Code}");
            return null;
        }
        return RpcCodec.Deserialize<RpcAck>(result.Payload).Code;
    }
}

public sealed class RewardOrders
{
    private readonly string _cs;
    public RewardOrders(string cs) => _cs = cs;

    // 同玩家先锁 player，与资产事务的加锁顺序一致。断线重入时只读原始奖励快照。
    public async Task<RewardOrder> ReserveAsync(long pid, string dayKey, RpcGrantRewardReq request, int dungeonId = 0)
    {
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var tx = await conn.BeginTransactionAsync();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@day", dayKey);
        cmd.Parameters.AddWithValue("@d", dungeonId);
        cmd.CommandText = "SELECT id FROM player WHERE id=@pid FOR UPDATE";
        if (await cmd.ExecuteScalarAsync() == null) throw new InvalidOperationException("Player missing");

        int ordinal = 0;
        string key = dayKey;
        if (dungeonId > 0)
        {
            cmd.CommandText = @"SELECT settled+1 FROM dungeon_daily
WHERE pid=@pid AND day=@day AND dungeonId=@d AND used>settled FOR UPDATE";
            var next = await cmd.ExecuteScalarAsync();
            if (next == null) return null;
            ordinal = Convert.ToInt32(next);
            key = $"dungeon:{dayKey}:{dungeonId}:{ordinal}";
        }
        else
        {
            cmd.CommandText = "SELECT 1 FROM player_daily WHERE pid=@pid AND dayKey=@day FOR UPDATE";
            if (await cmd.ExecuteScalarAsync() != null) return null;
        }

        cmd.CommandText = "SELECT pid,commandId,payload FROM reward_order WHERE pid=@pid AND claimKey=@key AND status=0";
        cmd.Parameters.AddWithValue("@key", key);
        RewardOrder order;
        using (var reader = await cmd.ExecuteReaderAsync())
            order = await reader.ReadAsync() ? Read(reader) : null;
        order ??= Insert(conn, tx, pid, key, request, dayKey, dungeonId, ordinal);
        await tx.CommitAsync();
        return order;
    }

    // 高价值拾取在发奖前单独持久化。即使 Scene 在此后消失，Base 仍可从原始请求恢复。
    public async Task<bool> ReservePickupAsync(long pid, string id, RpcGrantRewardReq request)
    {
        if (pid <= 0 || !AssetMethods.ValidId(id) || !id.StartsWith("rw-pick-", StringComparison.Ordinal)
            || request.Tid <= 0 || request.Num <= 0 || request.Coin != 0 || request.Exp != 0 ||
            request.Reason != "monster_drop") return false;
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var tx = await conn.BeginTransactionAsync();
        try { Insert(conn, tx, pid, id, request, commandId: id); }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            await tx.RollbackAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload FROM reward_order WHERE pid=@pid AND commandId=@id";
            cmd.Parameters.AddWithValue("@pid", pid);
            cmd.Parameters.AddWithValue("@id", id);
            return await cmd.ExecuteScalarAsync() is byte[] original &&
                original.AsSpan().SequenceEqual(RpcCodec.Serialize(request));
        }
        await tx.CommitAsync();
        return true;
    }

    private static RewardOrder Read(MySqlDataReader r) => new(r.GetInt64(0), r.GetString(1),
        RpcCodec.Deserialize<RpcGrantRewardReq>((byte[])r[2]), true);

    public static RewardOrder Insert(MySqlConnection conn, MySqlTransaction tx, long pid, string key,
        RpcGrantRewardReq req, string dayKey = "", int dungeonId = 0, int ordinal = 0, string commandId = null)
    {
        var id = commandId ?? "rw-" + Guid.NewGuid().ToString("N");
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT INTO reward_order(commandId,pid,claimKey,dayKey,dungeonId,ordinal,payload,retryAt,createdAt)
VALUES(@id,@pid,@key,@day,@d,@n,@payload,UNIX_TIMESTAMP()+15,UNIX_TIMESTAMP())";
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@pid", pid);
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@day", dayKey);
        cmd.Parameters.AddWithValue("@d", dungeonId);
        cmd.Parameters.AddWithValue("@n", ordinal);
        cmd.Parameters.AddWithValue("@payload", RpcCodec.Serialize(req));
        cmd.ExecuteNonQuery();
        return new RewardOrder(pid, id, req, false);
    }

    internal static async Task CompleteAsync(MySqlConnection conn, MySqlTransaction tx, AssetReceipt r)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@pid", r.PlayerId);
        cmd.Parameters.AddWithValue("@id", r.CommandId);
        cmd.CommandText = @"SELECT dayKey,dungeonId,ordinal,payload FROM reward_order
WHERE pid=@pid AND commandId=@id AND status=0 FOR UPDATE";
        string day;
        int dungeon, ordinal;
        using (var reader = await cmd.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync() || r.Method != (int)RpcMethod.GrantReward ||
                !SHA256.HashData((byte[])reader[3]).AsSpan().SequenceEqual(r.RequestHash))
                throw new InvalidOperationException("Reward intent mismatch");
            day = reader.GetString(0);
            dungeon = reader.GetInt32(1);
            ordinal = reader.GetInt32(2);
        }
        if (r.Code == ErrorCode.Ok && day.Length != 0)
        {
            cmd.Parameters.AddWithValue("@day", day);
            cmd.Parameters.AddWithValue("@d", dungeon);
            cmd.Parameters.AddWithValue("@n", ordinal);
            cmd.CommandText = dungeon == 0
                ? "INSERT INTO player_daily(pid,dayKey,`at`) VALUES(@pid,@day,UNIX_TIMESTAMP())"
                : @"UPDATE dungeon_daily SET settled=@n WHERE pid=@pid AND dungeonId=@d AND day=@day
AND settled=@n-1 AND used>=@n";
            if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Reward eligibility changed");
        }
        // 明确拒绝保留原始回执，释放业务唯一键，允许背包清理后发起新申请。
        cmd.CommandText = r.Code == ErrorCode.Ok
            ? "UPDATE reward_order SET status=1 WHERE commandId=@id"
            : "UPDATE reward_order SET status=2,claimKey=NULL WHERE commandId=@id";
        if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Reward finalization failed");
    }

    // 多实例抢占重试窗口。领取后宕机由下一轮重试接管，不持锁等待网络。
    public async Task<List<RewardOrder>> ClaimDueAsync()
    {
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var tx = await conn.BeginTransactionAsync();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT pid,commandId,payload,attempts FROM reward_order WHERE status=0 AND retryAt<=UNIX_TIMESTAMP()
ORDER BY retryAt LIMIT 16 FOR UPDATE SKIP LOCKED";
        var claimed = new List<(long Pid, string Id, byte[] Payload, int Attempts)>();
        using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                claimed.Add((reader.GetInt64(0), reader.GetString(1), (byte[])reader[2], reader.GetInt32(3)));
        }
        cmd.CommandText = @"UPDATE reward_order SET retryAt=UNIX_TIMESTAMP()+LEAST(300,15*(1 << LEAST(5,attempts))),
attempts=attempts+1 WHERE commandId=@id";
        var parameter = cmd.Parameters.Add("@id", MySqlDbType.VarChar);
        foreach (var order in claimed)
        {
            parameter.Value = order.Id;
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();

        // 先提交本批领取窗口。单张坏单只延迟自身，不能让排在它后面的所有单据回滚。
        var orders = new List<RewardOrder>(claimed.Count);
        foreach (var row in claimed)
        {
            if (row.Attempts >= 5) Log.Error($"[reward] 长期待确认 pid={row.Pid} cmd={row.Id}");
            try
            {
                if (row.Payload.Length == 0) throw new FormatException("Empty reward payload");
                var request = RpcCodec.Deserialize<RpcGrantRewardReq>(row.Payload);
                orders.Add(new RewardOrder(row.Pid, row.Id, request, true));
            }
            catch (Exception ex)
            {
                Log.Error($"[reward] 原单无法解析 pid={row.Pid} cmd={row.Id} attempts={row.Attempts + 1}", ex);
            }
        }
        return orders;
    }
}
