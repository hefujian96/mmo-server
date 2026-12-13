using System;
using System.Collections.Generic;
using System.Text;
using Mmo.Core.Diagnostics;
using MySqlConnector;

namespace Mmo.Server.ShopHost;

/// <summary>
/// 商店查询当日已购份数。写订单与扣款发货由 Data 同事务完成。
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

    private static long DayStartSec() => new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds();
}
