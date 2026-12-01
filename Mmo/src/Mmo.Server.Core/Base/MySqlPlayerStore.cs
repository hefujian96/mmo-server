using System;
using System.Collections.Generic;
using System.Threading;
using MySqlConnector;
using Mmo.Core.Diagnostics;
using Mmo.Game.Items;

namespace Mmo.Server.Core.Base;

/// <summary>
/// MySQL 版玩家数据仓库。
/// <para>
/// M1 采用"读时查库、写时直写"的简单模型（没有批量、没有缓存）：
/// 目标是先把真实数据库接上，验证 schema 与 id 生成。
/// M3 会换成 DataService 的批量写 + 脏标记。
/// </para>
/// </summary>
public sealed class MySqlPlayerStore : IPlayerStore
{
    private readonly string _cs;

    public string Kind => "mysql";

    public MySqlPlayerStore(string connectionString)
    {
        _cs = connectionString;
    }

    // ---------------------------------------------------------------- 连接

    private MySqlConnection Open()
    {
        var conn = new MySqlConnection(_cs);
        conn.Open();
        return conn;
    }

    /// <summary>连一次库，验证可用性。</summary>
    public static bool Test(string connectionString, out string error)
    {
        error = null;
        try
        {
            using var conn = new MySqlConnection(connectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1";
            cmd.ExecuteScalar();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>把连接串里的密码打码，用于日志。</summary>
    public static string SafeDescription(string connectionString)
    {
        try
        {
            var b = new MySqlConnectionStringBuilder(connectionString);
            return $"{b.Server}:{b.Port}/{b.Database} user={b.UserID}";
        }
        catch
        {
            return "(invalid connection string)";
        }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // ---------------------------------------------------------------- 账号

    public AccountRecord GetOrCreateAccount(string name, out bool created)
    {
        using var conn = Open();

        // 1) 先查
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT id, name, createdAt FROM account WHERE name = @n LIMIT 1";
            q.Parameters.AddWithValue("@n", name);
            using var r = q.ExecuteReader();
            if (r.Read())
            {
                created = false;
                return new AccountRecord
                {
                    AccountId = r.GetInt64(0),
                    Name = r.GetString(1),
                    CreatedAt = r.GetInt64(2),
                };
            }
        }

        // 2) 不存在则插入
        long now = Now();
        long id;
        using (var ins = conn.CreateCommand())
        {
            ins.CommandText = "INSERT INTO account (name, createdAt) VALUES (@n, @t)";
            ins.Parameters.AddWithValue("@n", name);
            ins.Parameters.AddWithValue("@t", now);
            ins.ExecuteNonQuery();
            id = ins.LastInsertedId;
        }

        created = true;
        Log.Info($"[store] 新账号 {id}({name})");

        return new AccountRecord { AccountId = id, Name = name, CreatedAt = now };
    }

    // ---------------------------------------------------------------- 角色

    public PlayerRecord GetOrCreatePlayer(long accountId)
    {
        var existing = GetPlayerOfAccount(accountId);
        if (existing != null) return existing;

        using var conn = Open();

        long now = Now();
        long pid;
        using (var ins = conn.CreateCommand())
        {
            ins.CommandText = @"
INSERT INTO player (accountId, name, job, level, exp, hp, maxHp, mp, maxMp, ucoin, mapId, posX, posZ, updatedAt)
VALUES (@a, '', 1, 1, 0, 100, 100, 50, 50, 0, 1, 0, 0, @t)";
            ins.Parameters.AddWithValue("@a", accountId);
            ins.Parameters.AddWithValue("@t", now);
            ins.ExecuteNonQuery();
            pid = ins.LastInsertedId;
        }

        string name = "冒险者" + pid;
        using (var upd = conn.CreateCommand())
        {
            upd.CommandText = "UPDATE player SET name = @name WHERE id = @id";
            upd.Parameters.AddWithValue("@name", name);
            upd.Parameters.AddWithValue("@id", pid);
            upd.ExecuteNonQuery();
        }

        Log.Info($"[store] 新角色 {pid}({name}) account={accountId}");

        return new PlayerRecord
        {
            PlayerId = pid,
            AccountId = accountId,
            Name = name,
            Job = 1,
            Level = 1,
            Hp = 100,
            MaxHp = 100,
            Mp = 50,
            MaxMp = 50,
            MapId = 1,
            UpdatedAt = now,
        };
    }

    public List<PlayerRecord> GetPlayersOfAccount(long accountId)
    {
        var list = new List<PlayerRecord>();
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + " FROM player WHERE accountId = @a ORDER BY id";
        cmd.Parameters.AddWithValue("@a", accountId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(ReadPlayer(r));
        return list;
    }

    public PlayerRecord GetPlayer(long playerId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + " FROM player WHERE id = @id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", playerId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPlayer(r) : null;
    }

    public PlayerRecord GetPlayerOfAccount(long accountId)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + " FROM player WHERE accountId = @a ORDER BY id LIMIT 1";
        cmd.Parameters.AddWithValue("@a", accountId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadPlayer(r) : null;
    }

    private const string SelectColumns =
        "SELECT id, accountId, name, job, level, exp, hp, maxHp, mp, maxMp, " +
        "ucoin, mapId, posX, posZ, equippedWeapon, updatedAt";

    private static PlayerRecord ReadPlayer(MySqlDataReader r) => new()
    {
        PlayerId = r.GetInt64(0),
        AccountId = r.GetInt64(1),
        Name = r.GetString(2),
        Job = r.GetInt32(3),
        Level = r.GetInt32(4),
        Exp = r.GetInt64(5),
        Hp = r.GetInt32(6),
        MaxHp = r.GetInt32(7),
        Mp = r.GetInt32(8),
        MaxMp = r.GetInt32(9),
        Ucoin = r.GetInt64(10),
        MapId = r.GetInt32(11),
        X = r.GetFloat(12),
        Z = r.GetFloat(13),
        EquippedWeapon = r.GetInt64(14),
        UpdatedAt = r.GetInt64(15),
    };

    // ---------------------------------------------------------------- 写

    public void UpdatePosition(long playerId, int mapId, float x, float z)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE player SET mapId=@m, posX=@x, posZ=@z, updatedAt=@t WHERE id=@id";
        cmd.Parameters.AddWithValue("@m", mapId);
        cmd.Parameters.AddWithValue("@x", x);
        cmd.Parameters.AddWithValue("@z", z);
        cmd.Parameters.AddWithValue("@t", Now());
        cmd.Parameters.AddWithValue("@id", playerId);
        cmd.ExecuteNonQuery();
    }

    public void UpdateProgress(long playerId, int level, long exp)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE player SET level=@l, exp=@e, updatedAt=@t WHERE id=@id";
        cmd.Parameters.AddWithValue("@l", level);
        cmd.Parameters.AddWithValue("@e", exp);
        cmd.Parameters.AddWithValue("@t", Now());
        cmd.Parameters.AddWithValue("@id", playerId);
        cmd.ExecuteNonQuery();
    }

    public bool AddItem(long playerId, int tid, int num)
    {
        if (tid <= 0 || num <= 0) return false;

        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO item_instance (id, ownerId, tid, num, strengthen, bound, affixes, updatedAt)
VALUES (@id, @owner, @tid, @num, 0, 0, NULL, @t)";
        cmd.Parameters.AddWithValue("@id", ItemIdGen.Next());
        cmd.Parameters.AddWithValue("@owner", playerId);
        cmd.Parameters.AddWithValue("@tid", tid);
        cmd.Parameters.AddWithValue("@num", num);
        cmd.Parameters.AddWithValue("@t", Now());
        return cmd.ExecuteNonQuery() > 0;
    }

    // ---------------------------------------------------------------- 统计

    public int PlayerCount
    {
        get
        {
            try
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM player";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch { return -1; }
        }
    }

    public int AccountCount
    {
        get
        {
            try
            {
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM account";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch { return -1; }
        }
    }

    /// <summary>M1 是直写，没有待落盘数据。</summary>
    public void Flush() { }

    public void Dispose() { }
}
