using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Common;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using MySqlConnector;
using ProtoBuf;

namespace Mmo.Server.Data;

[ProtoContract]
public sealed record PositionRow
{
    [ProtoMember(1)] public long PlayerId { get; init; }
    [ProtoMember(2)] public long Epoch { get; init; }
    [ProtoMember(3)] public long Sequence { get; init; }
    [ProtoMember(4)] public int MapId { get; init; }
    [ProtoMember(5)] public float X { get; init; }
    [ProtoMember(6)] public float Z { get; init; }

    public bool Valid => PlayerId > 0 && Epoch > 0 && Sequence > 0 && MapId > 0
        && float.IsFinite(X) && float.IsFinite(Z);
}

[ProtoContract]
public sealed class PositionBatch : IMessage
{
    [ProtoMember(1)] public PositionRow[] Rows { get; set; }
    public static readonly int Lanes = Setting("MMO_POSITION_LANES", 2, 1, 2, 4);

    internal static int Setting(string name, int fallback, params int[] supported)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(value)) return fallback;
        if (int.TryParse(value, out int n) && Array.IndexOf(supported, n) >= 0) return n;
        throw new ArgumentException($"Invalid {name}, allowed values {string.Join(',', supported)}");
    }

    public static int Lane(long playerId) => (int)(playerId % Lanes);
    public static bool MatchesLane(int lane, PositionRow[] rows)
    {
        if (lane < 1 || lane > Lanes || rows == null || rows.Length is < 1 or > 256) return false;
        long previous = 0;
        foreach (var row in rows)
        {
            if (row == null || !row.Valid || row.PlayerId <= previous || Lane(row.PlayerId) + 1 != lane)
                return false;
            previous = row.PlayerId;
        }
        return true;
    }
}

[ProtoContract]
public sealed class PositionResults : IMessage
{
    [ProtoMember(1)] public PositionStatus[] States { get; set; }
}

public interface IPositionWriter
{
    Task<bool> FenceAsync(long pid, long epoch);
    Task<PositionStatus[]> SaveAsync(PositionRow[] rows);
}

public sealed partial class RemoteDataWriter : IPositionWriter
{
    public async Task<bool> FenceAsync(long pid, long epoch)
    {
        var reply = await Client.CallAsync(RpcMethod.DataPositionFence, new RpcAck(), 2000, positionLane: PositionBatch.Lanes,
            opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()), sessionEpoch: epoch);
        return reply.Code == 0;
    }

    public async Task<PositionStatus[]> SaveAsync(PositionRow[] rows)
    {
        var reply = await Client.CallAsync(RpcMethod.DataPositions, new PositionBatch { Rows = rows }, 1800,
            positionLane: PositionBatch.Lane(rows[0].PlayerId) + 1);
        if (reply.Code != 0) throw new InvalidOperationException($"position batch failed {reply.Code}");
        return RpcCodec.Deserialize<PositionResults>(reply.Payload)?.States;
    }
}

public sealed partial class MySqlDataWriter : IPositionWriter
{
    // 接管只推进代次。保留上次已提交的坐标，重复请求不得重置已接收的序号。
    public async Task<bool> FenceAsync(long pid, long epoch)
    {
        if (pid <= 0 || epoch <= 0) return false;
        using var conn = new MySqlConnection(_cs);
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE player SET posEpoch=@e,posSeq=0 WHERE id=@p AND posEpoch<@e";
        cmd.Parameters.AddWithValue("@p", pid);
        cmd.Parameters.AddWithValue("@e", epoch);
        if (await cmd.ExecuteNonQueryAsync() == 1) return true;
        cmd.CommandText = "SELECT posEpoch FROM player WHERE id=@p";
        return await cmd.ExecuteScalarAsync() is long current && current == epoch;
    }

    public async Task<PositionStatus[]> SaveAsync(PositionRow[] rows)
    {
        if (rows == null || rows.Length is < 1 or > 256) throw new ArgumentException("Invalid position batch");
        long last = 0;
        foreach (var row in rows)
        {
            if (row == null || !row.Valid || row.PlayerId <= last)
                throw new ArgumentException("Expected distinct, sorted positions");
            last = row.PlayerId;
        }

        var perf = PerfStats.For("mysql", "positions");
        using var conn = new MySqlConnection(_cs);
        try
        {
            using (perf?.Measure(PerfStats.Stage.Open)) await conn.OpenAsync();
            using var tx = await conn.BeginTransactionAsync();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            var states = new PositionStatus[rows.Length];
            using (perf?.Measure(PerfStats.Stage.Apply))
            {
                for (int offset = 0; offset < rows.Length; offset += MaxPositionStatements)
                {
                    int count = Math.Min(MaxPositionStatements, rows.Length - offset);
                    await SaveChunkAsync(cmd, rows, offset, count, states);
                }
            }
            using (perf?.Measure(PerfStats.Stage.Commit)) await tx.CommitAsync();
            perf?.Finish(0);
            return states;
        }
        catch { perf?.Finish(500); throw; }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> SessionPositionSql = new();

    private static async Task SaveChunkAsync(MySqlCommand cmd, PositionRow[] rows, int offset, int count,
        PositionStatus[] states)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = SessionPositionSql.GetOrAdd(count, static n =>
        {
            var sql = new StringBuilder();
            for (int i = 0; i < n; i++)
                sql.Append($"UPDATE player SET mapId=@m{i},posX=@x{i},posZ=@z{i},posVersion=posVersion+1,posSeq=@s{i},updatedAt=UNIX_TIMESTAMP() WHERE id=@p{i} AND posEpoch=@e{i} AND posSeq<@s{i};");
            return sql.ToString();
        });
        for (int i = 0; i < count; i++)
        {
            var row = rows[offset + i];
            cmd.Parameters.AddWithValue($"@p{i}", row.PlayerId);
            cmd.Parameters.AddWithValue($"@e{i}", row.Epoch);
            cmd.Parameters.AddWithValue($"@s{i}", row.Sequence);
            cmd.Parameters.AddWithValue($"@m{i}", row.MapId);
            cmd.Parameters.AddWithValue($"@x{i}", row.X);
            cmd.Parameters.AddWithValue($"@z{i}", row.Z);
        }
        if (await cmd.ExecuteNonQueryAsync() == count)
        {
            Array.Fill(states, PositionStatus.Committed, offset, count);
            return;
        }

        // 有跳过的行才查证，防止把不存在的玩家、旧会话或同版本异内容当作成功。
        var query = new StringBuilder("SELECT id,posEpoch,posSeq,mapId,CAST(posX AS DOUBLE),CAST(posZ AS DOUBLE) FROM player WHERE id IN (");
        for (int i = 0; i < count; i++) query.Append(i == 0 ? "@p0" : $",@p{i}");
        cmd.CommandText = query.Append(") ORDER BY id FOR UPDATE").ToString();
        Array.Fill(states, PositionStatus.Missing, offset, count);
        using var reader = await cmd.ExecuteReaderAsync();
        int index = offset;
        while (await reader.ReadAsync())
        {
            while (rows[index].PlayerId < reader.GetInt64(0)) index++;
            var row = rows[index];
            long epoch = reader.GetInt64(1), seq = reader.GetInt64(2);
            states[index] = epoch > row.Epoch || (epoch == row.Epoch && seq > row.Sequence)
                ? PositionStatus.Superseded
                : epoch == row.Epoch && seq == row.Sequence && reader.GetInt32(3) == row.MapId &&
                    (float)reader.GetDouble(4) == row.X && (float)reader.GetDouble(5) == row.Z
                    ? PositionStatus.Committed : PositionStatus.Conflict;
        }
    }
}
