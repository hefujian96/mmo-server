using System;
using Mmo.Core.Diagnostics;
using MySqlConnector;

namespace Mmo.Server.DungeonHost;

/// <summary>
/// 副本每日进度（`dungeon_daily`）：used = 今天进了几次，settled = 已结算几次。
/// <para>settled 必须单独记：玩家可能进了本但中途退出（不结算），也可能结算后重复点。</para>
/// </summary>
public sealed class DungeonDb : IDisposable
{
    private readonly string _cs;

    public DungeonDb(string connectionString) => _cs = connectionString;

    public void Dispose() { }

    private MySqlConnection Open()
    {
        var conn = new MySqlConnection(_cs);
        conn.Open();
        return conn;
    }

    public (int used, int settled) Progress(long pid, int dungeonId)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT used,settled FROM dungeon_daily WHERE pid=@p AND dungeonId=@d AND day=@y";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@d", dungeonId);
            cmd.Parameters.AddWithValue("@y", Today());

            using var r = cmd.ExecuteReader();
            if (r.Read()) return (r.GetInt32(0), r.GetInt32(1));
        }
        catch (Exception ex) { Log.Warn($"[dungeon] Progress 失败 pid={pid}：{ex.Message}"); }

        return (0, 0);
    }

    /// <summary>原子扣一次进入次数（used &lt; limit 才会成功）。</summary>
    public bool TryConsumeEntry(long pid, int dungeonId, int limit)
    {
        try
        {
            using var conn = Open();

            using (var ins = conn.CreateCommand())
            {
                ins.CommandText = @"INSERT INTO dungeon_daily (pid,dungeonId,day,used,settled) VALUES (@p,@d,@y,0,0)
ON DUPLICATE KEY UPDATE used=used";
                ins.Parameters.AddWithValue("@p", pid);
                ins.Parameters.AddWithValue("@d", dungeonId);
                ins.Parameters.AddWithValue("@y", Today());
                ins.ExecuteNonQuery();
            }

            using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE dungeon_daily SET used=used+1 WHERE pid=@p AND dungeonId=@d AND day=@y AND used<@l";
            upd.Parameters.AddWithValue("@p", pid);
            upd.Parameters.AddWithValue("@d", dungeonId);
            upd.Parameters.AddWithValue("@y", Today());
            upd.Parameters.AddWithValue("@l", limit);
            return upd.ExecuteNonQuery() > 0;
        }
        catch (Exception ex)
        {
            Log.Error($"[dungeon] TryConsumeEntry 失败 pid={pid}", ex);
            return false;
        }
    }

    /// <summary>结算一次（settled &lt; used 才会成功，天然防重复领奖）。</summary>
    public bool TrySettle(long pid, int dungeonId)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE dungeon_daily SET settled=settled+1 WHERE pid=@p AND dungeonId=@d AND day=@y AND settled<used";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@d", dungeonId);
            cmd.Parameters.AddWithValue("@y", Today());
            return cmd.ExecuteNonQuery() > 0;
        }
        catch (Exception ex)
        {
            Log.Error($"[dungeon] TrySettle 失败 pid={pid}", ex);
            return false;
        }
    }

    /// <summary>
    /// 回滚一次结算（发奖失败时用）：settled 减 1，玩家可以重试。
    /// </summary>
    public bool TryUnsettle(long pid, int dungeonId)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE dungeon_daily SET settled=settled-1 WHERE pid=@p AND dungeonId=@d AND day=@y AND settled>0";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@d", dungeonId);
            cmd.Parameters.AddWithValue("@y", Today());
            return cmd.ExecuteNonQuery() > 0;
        }
        catch (Exception ex)
        {
            Log.Error($"[dungeon] TryUnsettle 失败 pid={pid}", ex);
            return false;
        }
    }

    private static string Today() => DateTime.Now.ToString("yyyy-MM-dd");
}
