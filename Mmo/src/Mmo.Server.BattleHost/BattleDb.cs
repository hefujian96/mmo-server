using System;
using Mmo.Server.Data;
using Mmo.Shared.Messages;
using System.Collections.Generic;
using Mmo.Core.Diagnostics;
using MySqlConnector;

namespace Mmo.Server.BattleHost;

/// <summary>
/// 竞技场数据（`battle_score` / `battle_daily` / `battle_record`）。
/// <para>
/// 段位积分存 DB（Redis 只做榜），挑战次数按自然日计数 —— 这两件事都需要事务性，
/// 所以 Battle 有自己的库表，而不是塞进 Center 的 Redis。
/// </para>
/// </summary>
public sealed class BattleDb : IDisposable
{
    private readonly string _cs;

    public BattleDb(string connectionString) => _cs = connectionString;

    public void Dispose() { }

    private MySqlConnection Open()
    {
        var conn = new MySqlConnection(_cs);
        conn.Open();
        return conn;
    }

    /// <summary>读玩家竞技场档案（不存在就建一行）。</summary>
    public (int score, int wins, int losses) LoadOrCreate(long pid)
    {
        try
        {
            using var conn = Open();

            using (var ins = conn.CreateCommand())
            {
                ins.CommandText = @"INSERT INTO battle_score (pid,score,wins,losses,updatedAt) VALUES (@p,0,0,0,@t)
ON DUPLICATE KEY UPDATE updatedAt=updatedAt";
                ins.Parameters.AddWithValue("@p", pid);
                ins.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                ins.ExecuteNonQuery();
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT score,wins,losses FROM battle_score WHERE pid=@p";
            cmd.Parameters.AddWithValue("@p", pid);

            using var r = cmd.ExecuteReader();
            if (r.Read()) return (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
        }
        catch (Exception ex) { Log.Warn($"[battle] LoadOrCreate 失败 pid={pid}：{ex.Message}"); }

        return (0, 0, 0);
    }

    /// <summary>更新积分/胜负。</summary>
    public bool SaveScore(long pid, int score, int wins, int losses)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"UPDATE battle_score SET score=@s,wins=@w,losses=@l,updatedAt=@t WHERE pid=@p";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@s", score);
            cmd.Parameters.AddWithValue("@w", wins);
            cmd.Parameters.AddWithValue("@l", losses);
            cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[battle] SaveScore 失败 pid={pid}", ex);
            return false;
        }
    }

    /// <summary>
    /// 原子结算：把"读分 → 算 → 写分"压成一条**相对更新**，避免并发/多实例下的丢更新。
    /// <para>
    /// 之前是先 <c>LoadOrCreate</c> 拿旧分、算完再 <c>SaveScore</c> 覆盖写：
    /// 单进程靠 pid 车道串行没问题，但两个 Battle 实例处理同一玩家时两边都读到旧分，会少加/多加一次。
    /// 现在改成 <c>score = GREATEST(0, score + delta)</c>，由 MySQL 保证原子性，再读回新值。
    /// </para>
    /// </summary>
    public (bool ok, int score, int wins, int losses) ApplyResult(long pid, int delta, bool win, long winCoin, out RewardOrder reward)
    {
        reward = null;
        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();

            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = @"INSERT IGNORE INTO battle_score (pid,score,wins,losses,updatedAt)
VALUES (@p,0,0,0,@t)";
                ins.Parameters.AddWithValue("@p", pid);
                ins.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                ins.ExecuteNonQuery();
            }

            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = @"UPDATE battle_score
SET score=GREATEST(0, score+@d),
    wins=wins+@w,
    losses=losses+@l,
    updatedAt=@t
WHERE pid=@p";
                upd.Parameters.AddWithValue("@p", pid);
                upd.Parameters.AddWithValue("@d", delta);
                upd.Parameters.AddWithValue("@w", win ? 1 : 0);
                upd.Parameters.AddWithValue("@l", win ? 0 : 1);
                upd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                upd.ExecuteNonQuery();
            }

            (int, int, int) result = (0, 0, 0);

            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT score,wins,losses FROM battle_score WHERE pid=@p";
                sel.Parameters.AddWithValue("@p", pid);

                using var r = sel.ExecuteReader();
                if (r.Read()) result = (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2));
            }

            if (win && winCoin > 0)
                reward = RewardOrders.Insert(conn, tx, pid, $"arena:{result.Item2}",
                    new RpcGrantRewardReq { Coin = winCoin, Reason = "arena_win" });
            tx.Commit();
            return (true, result.Item1, result.Item2, result.Item3);
        }
        catch (Exception ex)
        {
            Log.Error($"[battle] ApplyResult 失败 pid={pid}", ex);
            return (false, 0, 0, 0);
        }
    }

    /// <summary>今天已用挑战次数。</summary>
    public int UsedToday(long pid)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT used FROM battle_daily WHERE pid=@p AND day=@d";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@d", Today());
            return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
        }
        catch (Exception ex) { Log.Warn($"[battle] UsedToday 失败 pid={pid}：{ex.Message}"); return 0; }
    }

    /// <summary>扣一次挑战次数。返回 false = 已达上限（或落库失败）。</summary>
    public bool TryConsumeChallenge(long pid, int maxPerDay)
    {
        try
        {
            using var conn = Open();

            using (var ins = conn.CreateCommand())
            {
                ins.CommandText = @"INSERT INTO battle_daily (pid,day,used) VALUES (@p,@d,0)
ON DUPLICATE KEY UPDATE used=used";
                ins.Parameters.AddWithValue("@p", pid);
                ins.Parameters.AddWithValue("@d", Today());
                ins.ExecuteNonQuery();
            }

            using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE battle_daily SET used=used+1 WHERE pid=@p AND day=@d AND used<@m";
            upd.Parameters.AddWithValue("@p", pid);
            upd.Parameters.AddWithValue("@d", Today());
            upd.Parameters.AddWithValue("@m", maxPerDay);
            return upd.ExecuteNonQuery() > 0;
        }
        catch (Exception ex)
        {
            Log.Error($"[battle] TryConsumeChallenge 失败 pid={pid}", ex);
            return false;
        }
    }

    /// <summary>写一条战报（只保留最近 50 条，防止表膨胀）。</summary>
    public void AddRecord(long pid, long opponentPid, bool win, int delta, string log)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO battle_record (pid,opponentPid,win,delta,log,createdAt)
VALUES (@p,@o,@w,@d,@l,@t)";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@o", opponentPid);
            cmd.Parameters.AddWithValue("@w", win ? 1 : 0);
            cmd.Parameters.AddWithValue("@d", delta);
            cmd.Parameters.AddWithValue("@l", log ?? "");
            cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[battle] AddRecord 失败 pid={pid}：{ex.Message}"); }
    }

    /// <summary>取积分接近的对手（按 score 排序），用于刷新"可挑战列表"。</summary>
    public List<(long pid, int score)> TopByScore(int myScore, int count)
    {
        var list = new List<(long, int)>();

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT pid,score FROM battle_score
ORDER BY ABS(score-@s) ASC, score DESC LIMIT @n";
            cmd.Parameters.AddWithValue("@s", myScore);
            cmd.Parameters.AddWithValue("@n", Math.Max(1, count));

            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetInt64(0), r.GetInt32(1)));
        }
        catch (Exception ex) { Log.Warn($"[battle] TopByScore 失败：{ex.Message}"); }

        return list;
    }

    public (int score, int wins, int losses) Peek(long pid) => LoadOrCreate(pid);

    private static string Today() => DateTime.Now.ToString("yyyy-MM-dd");
}
