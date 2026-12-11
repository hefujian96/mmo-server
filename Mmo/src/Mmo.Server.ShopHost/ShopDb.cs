using System;
using System.Collections.Generic;
using System.Text;
using Mmo.Core.Diagnostics;
using MySqlConnector;

namespace Mmo.Server.ShopHost;

/// <summary>
/// 商店的订单表（`shop_order`）。只做两件事：
/// ① 记录每一笔购买（审计：谁、买了什么、多少钱）；
/// ② 统计"今天已买份数"（限购）。
/// <para>为什么单独建表而不是塞进 Base：**碰资产的操作必须有自己的账**，这样对账/回滚才有依据。</para>
/// </summary>
public sealed class ShopDb : IDisposable
{
    private readonly string _cs;

    public ShopDb(string connectionString) => _cs = connectionString;

    public void Dispose() { }

    private MySqlConnection Open()
    {
        var conn = new MySqlConnection(_cs);
        conn.Open();
        return conn;
    }

    /// <summary>某玩家今天买某个 tid 的份数（按本地自然日）。</summary>
    public int BoughtToday(long pid, int tid)
    {
        long dayStart = DayStartSec();

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT IFNULL(SUM(num),0) FROM shop_order WHERE pid=@p AND tid=@t AND createdAt>=@s";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@t", tid);
            cmd.Parameters.AddWithValue("@s", dayStart);
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
        catch (Exception ex)
        {
            Log.Warn($"[shop] BoughtToday 失败 pid={pid} tid={tid}：{ex.Message}");
            return 0;
        }
    }

    /// <summary>批量取某玩家今天所有商品的已买份数（列表页一次查完）。</summary>
    public Dictionary<int, int> BoughtTodayAll(long pid, IReadOnlyCollection<int> tids)
    {
        var map = new Dictionary<int, int>();
        if (tids == null || tids.Count == 0) return map;

        long dayStart = DayStartSec();

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();

            var sb = new StringBuilder("SELECT tid,IFNULL(SUM(num),0) FROM shop_order WHERE pid=@p AND createdAt>=@s AND tid IN (");
            int i = 0;
            foreach (int tid in tids)
            {
                if (i > 0) sb.Append(',');
                sb.Append("@t").Append(i);
                cmd.Parameters.AddWithValue("@t" + i, tid);
                i++;
            }
            sb.Append(") GROUP BY tid");

            cmd.CommandText = sb.ToString();
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@s", dayStart);

            using var r = cmd.ExecuteReader();
            while (r.Read()) map[r.GetInt32(0)] = r.GetInt32(1);
        }
        catch (Exception ex)
        {
            Log.Warn($"[shop] BoughtTodayAll 失败 pid={pid}：{ex.Message}");
        }

        return map;
    }

    /// <summary>写一笔订单。返回 false 表示落库失败（调用方要计数）。</summary>
    public bool AddOrder(long pid, int tid, int num, long cost, string trace)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO shop_order (pid,tid,num,cost,trace,createdAt)
VALUES (@p,@t,@n,@c,@tr,@at)";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@t", tid);
            cmd.Parameters.AddWithValue("@n", num);
            cmd.Parameters.AddWithValue("@c", cost);
            cmd.Parameters.AddWithValue("@tr", trace ?? "");
            cmd.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[shop] AddOrder 失败 pid={pid} tid={tid}", ex);
            return false;
        }
    }

    private static long DayStartSec() => new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds();
}
