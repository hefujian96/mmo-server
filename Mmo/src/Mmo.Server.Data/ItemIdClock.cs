using System;
using MySqlConnector;

namespace Mmo.Server.Data;

/// <summary>每次预留同一机器号下的 16384 个编号。重复部署和快速重启也会拿到不同的逻辑秒。</summary>
public sealed class ItemIdClock
{
    private readonly string _cs;
    private readonly byte _machine;

    public ItemIdClock(string connectionString, byte machine)
    {
        _cs = connectionString;
        _machine = machine;
    }

    public long Reserve(long minimum)
    {
        using var conn = new MySqlConnection(_cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = 3;
        // 同一连接，单条自提交写先完成，再读本连接的结果。响应丢失只跳号，不复用。
        cmd.CommandText = @"INSERT INTO item_id_clock(machineId,logicalSecond)
VALUES(@machine,LAST_INSERT_ID(@minimum))
ON DUPLICATE KEY UPDATE logicalSecond=LAST_INSERT_ID(GREATEST(logicalSecond+1,@minimum));
SELECT LAST_INSERT_ID()";
        cmd.Parameters.AddWithValue("@machine", _machine);
        cmd.Parameters.AddWithValue("@minimum", minimum);
        long reserved = Convert.ToInt64(cmd.ExecuteScalar());
        if (reserved < minimum) throw new InvalidOperationException("Invalid item sequence reservation");
        return reserved;
    }
}
