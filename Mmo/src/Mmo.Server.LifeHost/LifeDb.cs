using System;
using System.Collections.Generic;
using Mmo.Core.Diagnostics;
using MySqlConnector;

namespace Mmo.Server.LifeHost;

/// <summary>
/// Life 数据表（`player_life`）：玩家拥有的时装/坐骑/宠物，以及当前装备的是哪一个。
/// <para>一行 = 玩家拥有的一个条目；equipped 是冗余标记（同一个 kind 只允许一行为 1）。</para>
/// </summary>
public sealed class LifeDb : IDisposable
{
    private readonly string _cs;

    public LifeDb(string connectionString) => _cs = connectionString;

    public void Dispose() { }

    private MySqlConnection Open()
    {
        var conn = new MySqlConnection(_cs);
        conn.Open();
        return conn;
    }

    /// <summary>加载玩家所有条目。</summary>
    public void Load(long pid, HashSet<(int kind, int itemId)> owned, Dictionary<int, int> equipped)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT kind,itemId,equipped FROM player_life WHERE pid=@p";
            cmd.Parameters.AddWithValue("@p", pid);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                int kind = r.GetInt32(0), itemId = r.GetInt32(1);
                bool isEquipped = r.GetInt32(2) != 0;

                owned.Add((kind, itemId));
                if (isEquipped) equipped[kind] = itemId;
            }
        }
        catch (Exception ex) { Log.Warn($"[life] 加载失败 pid={pid}：{ex.Message}"); }
    }

    /// <summary>解锁一条。返回 false = 已拥有或落库失败。</summary>
    public bool Add(long pid, int kind, int itemId)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO player_life (pid,kind,itemId,equipped,since) VALUES (@p,@k,@i,0,@t)
ON DUPLICATE KEY UPDATE since=since";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@k", kind);
            cmd.Parameters.AddWithValue("@i", itemId);
            cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return cmd.ExecuteNonQuery() > 0;
        }
        catch (Exception ex)
        {
            Log.Error($"[life] 解锁失败 pid={pid} kind={kind} item={itemId}", ex);
            return false;
        }
    }

    /// <summary>装备某个条目：同一 kind 先全部清零，再把这一个置 1（两条语句一个事务）。</summary>
    public bool Equip(long pid, int kind, int itemId)
    {
        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();

            using (var clear = conn.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "UPDATE player_life SET equipped=0 WHERE pid=@p AND kind=@k";
                clear.Parameters.AddWithValue("@p", pid);
                clear.Parameters.AddWithValue("@k", kind);
                clear.ExecuteNonQuery();
            }

            int affected;
            using (var set = conn.CreateCommand())
            {
                set.Transaction = tx;
                set.CommandText = "UPDATE player_life SET equipped=1 WHERE pid=@p AND kind=@k AND itemId=@i";
                set.Parameters.AddWithValue("@p", pid);
                set.Parameters.AddWithValue("@k", kind);
                set.Parameters.AddWithValue("@i", itemId);
                affected = set.ExecuteNonQuery();
            }

            tx.Commit();
            return affected > 0;
        }
        catch (Exception ex)
        {
            Log.Error($"[life] 装备失败 pid={pid} kind={kind} item={itemId}", ex);
            return false;
        }
    }
}
