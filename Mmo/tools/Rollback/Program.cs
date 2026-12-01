using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using MySqlConnector;

namespace Mmo.Tools.Rollback;

/// <summary>
/// 回档工具（M3）。
/// <para>
/// 用法：
/// <code>
/// Rollback --player 1001 --to "-1h"          // 单玩家回档到 1 小时前
/// Rollback --player 1001 --to 1767000000     // 指定 Unix 时间戳
/// Rollback --list                            // 列出该玩家所有快照
/// </code>
/// 恢复 = 找 T 之前最近的快照 → 写回 player/item_instance/player_equip
/// （item_log 的重放留作 M4，因为需要逐条解析 delta）
/// </para>
/// </summary>
internal static class Program
{
    private const string DefaultCs =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;";

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = System.Text.Encoding.UTF8; } catch { }

        long playerId = 0;
        long targetTs = 0;
        bool list = false;
        string cs = DefaultCs;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--player": playerId = long.Parse(args[++i]); break;
                case "--to": targetTs = ParseTime(args[++i]); break;
                case "--list": list = true; break;
                case "--cs": cs = args[++i]; break;
                case "--help":
                case "-h":
                    PrintHelp();
                    return 0;
            }
        }

        if (playerId <= 0)
        {
            PrintHelp();
            return 1;
        }

        using var conn = new MySqlConnection(cs);
        conn.Open();

        if (list)
        {
            ListSnapshots(conn, playerId);
            return 0;
        }

        if (targetTs <= 0) targetTs = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();

        return Restore(conn, playerId, targetTs) ? 0 : 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("用法：");
        Console.WriteLine("  Rollback --player <id> --to <时间>    回档（时间支持 -1h / -30m / unix 秒）");
        Console.WriteLine("  Rollback --player <id> --list         列出快照");
        Console.WriteLine("  Rollback --cs <连接串>                指定数据库");
    }

    private static long ParseTime(string s)
    {
        if (long.TryParse(s, out long ts) && ts > 1_000_000_000) return ts;

        if (s.StartsWith("-") && s.Length > 1)
        {
            char unit = s[^1];
            if (int.TryParse(s[1..^1], out int n))
            {
                var now = DateTimeOffset.UtcNow;
                return unit switch
                {
                    'h' => now.AddHours(-n).ToUnixTimeSeconds(),
                    'm' => now.AddMinutes(-n).ToUnixTimeSeconds(),
                    'd' => now.AddDays(-n).ToUnixTimeSeconds(),
                    _ => now.ToUnixTimeSeconds(),
                };
            }
        }

        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt.ToUnixTimeSeconds();

        return 0;
    }

    private static void ListSnapshots(MySqlConnection conn, long playerId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, batchId, createdAt, LENGTH(payload) FROM player_snapshot WHERE playerId=@p ORDER BY id DESC LIMIT 20";
        cmd.Parameters.AddWithValue("@p", playerId);

        using var r = cmd.ExecuteReader();
        Console.WriteLine($"玩家 {playerId} 的快照：");
        Console.WriteLine("  id\tbatchId\t\t时间\t\t\t大小");

        int n = 0;
        while (r.Read())
        {
            var t = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)).ToLocalTime();
            Console.WriteLine($"  {r.GetInt64(0)}\t{r.GetString(1)}\t{t:yyyy-MM-dd HH:mm:ss}\t{r.GetInt64(3)}B");
            n++;
        }

        if (n == 0) Console.WriteLine("  （没有快照）");
    }

    private static bool Restore(MySqlConnection conn, long playerId, long targetTs)
    {
        // ① 找 T 之前最近的快照
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload, createdAt FROM player_snapshot WHERE playerId=@p AND createdAt<=@t ORDER BY createdAt DESC LIMIT 1";
        cmd.Parameters.AddWithValue("@p", playerId);
        cmd.Parameters.AddWithValue("@t", targetTs);

        string payload = null;
        long snapTs = 0;

        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
            {
                payload = System.Text.Encoding.UTF8.GetString((byte[])r.GetValue(0));
                snapTs = r.GetInt64(1);
            }
        }

        if (payload == null)
        {
            Console.WriteLine($"[x] 找不到 {DateTimeOffset.FromUnixTimeSeconds(targetTs):yyyy-MM-dd HH:mm:ss} 之前的快照");
            return false;
        }

        var dto = JsonSerializer.Deserialize<Mmo.Server.Data.SnapshotService.SnapshotDto>(payload);
        if (dto == null)
        {
            Console.WriteLine("[x] 快照解析失败");
            return false;
        }

        Console.WriteLine($"[*] 使用快照 {DateTimeOffset.FromUnixTimeSeconds(snapTs):yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine($"[*] 玩家 {playerId} Lv{dto.Level} exp={dto.Exp} coin={dto.Coin} items={dto.Items.Count}");

        // ② 写回
        using var tx = conn.BeginTransaction();

        using (var up = conn.CreateCommand())
        {
            up.Transaction = tx;
            up.CommandText = @"
UPDATE player SET level=@lv, exp=@exp, ucoin=@coin, hp=@hp, maxHp=@mhp, mp=@mp, maxMp=@mmp,
  mapId=@map, posX=@x, posZ=@z, updatedAt=@t WHERE id=@id";
            up.Parameters.AddWithValue("@lv", dto.Level);
            up.Parameters.AddWithValue("@exp", dto.Exp);
            up.Parameters.AddWithValue("@coin", dto.Coin);
            up.Parameters.AddWithValue("@hp", dto.Hp);
            up.Parameters.AddWithValue("@mhp", dto.MaxHp);
            up.Parameters.AddWithValue("@mp", dto.Mp);
            up.Parameters.AddWithValue("@mmp", dto.MaxMp);
            up.Parameters.AddWithValue("@map", dto.MapId);
            up.Parameters.AddWithValue("@x", dto.X);
            up.Parameters.AddWithValue("@z", dto.Z);
            up.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            up.Parameters.AddWithValue("@id", playerId);
            up.ExecuteNonQuery();
        }

        // 物品：先删后插（快照是权威状态）
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM item_instance WHERE ownerId=@o";
            del.Parameters.AddWithValue("@o", playerId);
            del.ExecuteNonQuery();
        }

        using (var del2 = conn.CreateCommand())
        {
            del2.Transaction = tx;
            del2.CommandText = "DELETE FROM player_equip WHERE playerId=@p";
            del2.Parameters.AddWithValue("@p", playerId);
            del2.ExecuteNonQuery();
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        foreach (var it in dto.Items)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO item_instance (id, ownerId, tid, num, strengthen, bound, updatedAt) VALUES (@id,@o,@tid,@n,@st,@b,@t)";
            ins.Parameters.AddWithValue("@id", it.Id);
            ins.Parameters.AddWithValue("@o", playerId);
            ins.Parameters.AddWithValue("@tid", it.Tid);
            ins.Parameters.AddWithValue("@n", it.Num);
            ins.Parameters.AddWithValue("@st", it.St);
            ins.Parameters.AddWithValue("@b", it.Bd);
            ins.Parameters.AddWithValue("@t", now);
            ins.ExecuteNonQuery();

            if (it.Eq != 0)
            {
                using var eq = conn.CreateCommand();
                eq.Transaction = tx;
                eq.CommandText = "INSERT INTO player_equip (playerId, slot, instanceId) VALUES (@p,@s,@i)";
                eq.Parameters.AddWithValue("@p", playerId);
                eq.Parameters.AddWithValue("@s", it.Eq);
                eq.Parameters.AddWithValue("@i", it.Id);
                eq.ExecuteNonQuery();
            }
        }

        tx.Commit();
        Console.WriteLine("[✓] 回档完成。请让该玩家重新登录。");
        return true;
    }
}
