using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MySqlConnector;
using Mmo.Core.Diagnostics;
using Mmo.Game.Items;

namespace Mmo.Server.Core.Base;

/// <summary>
/// MySQL 版玩家数据仓库。
/// <para>
/// **M5-11 起核心路径全异步**：所有查询用 <c>*Async</c> ADO 调用，
/// 同步方法退化为 <c>GetAwaiter().GetResult()</c> 的包装，只为兼容旧调用点。
/// </para>
/// <para>
/// 为什么重要：同步查库会**阻塞线程池线程**。高并发登录时线程池被吃光，
/// 连 accept 的续体都排不上队 → 端口 backlog 溢出 → 内核回 RST（就是那个 1023 天花板）。
/// </para>
/// </summary>
public sealed class MySqlPlayerStore : IPlayerStore
{
    private readonly string _cs;

    public string Kind => "mysql";

    public MySqlPlayerStore(string connectionString) => _cs = connectionString;

    // ---------------------------------------------------------------- 连接

    private async Task<MySqlConnection> OpenAsync()
    {
        var conn = new MySqlConnection(_cs);
        await conn.OpenAsync().ConfigureAwait(false);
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

    public async Task<(AccountRecord rec, bool created)> GetOrCreateAccountAsync(string name)
    {
        await using var conn = await OpenAsync().ConfigureAwait(false);

        // 1) 先查
        await using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT id, name, createdAt FROM account WHERE name = @n LIMIT 1";
            q.Parameters.AddWithValue("@n", name);

            await using var r = await q.ExecuteReaderAsync().ConfigureAwait(false);
            if (await r.ReadAsync().ConfigureAwait(false))
            {
                return (new AccountRecord
                {
                    AccountId = r.GetInt64(0),
                    Name = r.GetString(1),
                    CreatedAt = r.GetInt64(2),
                }, false);
            }
        }

        // 2) 不存在则插入
        long now = Now();
        long id;

        await using (var ins = conn.CreateCommand())
        {
            ins.CommandText = "INSERT INTO account (name, createdAt) VALUES (@n, @t)";
            ins.Parameters.AddWithValue("@n", name);
            ins.Parameters.AddWithValue("@t", now);
            await ins.ExecuteNonQueryAsync().ConfigureAwait(false);
            id = ins.LastInsertedId;
        }

        Log.Info($"[store] 新账号 {id}({name})");
        return (new AccountRecord { AccountId = id, Name = name, CreatedAt = now }, true);
    }

    public AccountRecord GetOrCreateAccount(string name, out bool created)
    {
        var (rec, c) = GetOrCreateAccountAsync(name).GetAwaiter().GetResult();
        created = c;
        return rec;
    }

    // ---------------------------------------------------------------- 角色

    public async Task<PlayerRecord> GetOrCreatePlayerAsync(long accountId)
    {
        var existing = await GetPlayerOfAccountAsync(accountId).ConfigureAwait(false);
        if (existing != null) return existing;

        await using var conn = await OpenAsync().ConfigureAwait(false);

        long now = Now();
        long pid;

        await using (var ins = conn.CreateCommand())
        {
            ins.CommandText = @"
INSERT INTO player (accountId, name, job, level, exp, hp, maxHp, mp, maxMp, ucoin, mapId, posX, posZ, updatedAt)
VALUES (@a, '', 1, 1, 0, 100, 100, 50, 50, 0, 1, 0, 0, @t)";
            ins.Parameters.AddWithValue("@a", accountId);
            ins.Parameters.AddWithValue("@t", now);
            await ins.ExecuteNonQueryAsync().ConfigureAwait(false);
            pid = ins.LastInsertedId;
        }

        string name = "冒险者" + pid;

        await using (var upd = conn.CreateCommand())
        {
            upd.CommandText = "UPDATE player SET name = @name WHERE id = @id";
            upd.Parameters.AddWithValue("@name", name);
            upd.Parameters.AddWithValue("@id", pid);
            await upd.ExecuteNonQueryAsync().ConfigureAwait(false);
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

    public PlayerRecord GetOrCreatePlayer(long accountId)
        => GetOrCreatePlayerAsync(accountId).GetAwaiter().GetResult();

    public async Task<List<PlayerRecord>> GetPlayersOfAccountAsync(long accountId)
    {
        var list = new List<PlayerRecord>();

        await using var conn = await OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + " FROM player WHERE accountId = @a ORDER BY id";
        cmd.Parameters.AddWithValue("@a", accountId);

        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await r.ReadAsync().ConfigureAwait(false)) list.Add(ReadPlayer(r));

        return list;
    }

    public List<PlayerRecord> GetPlayersOfAccount(long accountId)
        => GetPlayersOfAccountAsync(accountId).GetAwaiter().GetResult();

    public async Task<PlayerRecord> GetPlayerAsync(long playerId)
    {
        await using var conn = await OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + " FROM player WHERE id = @id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", playerId);

        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        return await r.ReadAsync().ConfigureAwait(false) ? ReadPlayer(r) : null;
    }

    public PlayerRecord GetPlayer(long playerId)
        => GetPlayerAsync(playerId).GetAwaiter().GetResult();

    public async Task<PlayerRecord> GetPlayerOfAccountAsync(long accountId)
    {
        await using var conn = await OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + " FROM player WHERE accountId = @a ORDER BY id LIMIT 1";
        cmd.Parameters.AddWithValue("@a", accountId);

        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        return await r.ReadAsync().ConfigureAwait(false) ? ReadPlayer(r) : null;
    }

    public PlayerRecord GetPlayerOfAccount(long accountId)
        => GetPlayerOfAccountAsync(accountId).GetAwaiter().GetResult();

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

    public async Task UpdatePositionAsync(long playerId, int mapId, float x, float z)
    {
        await using var conn = await OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE player SET mapId=@m, posX=@x, posZ=@z, updatedAt=@t WHERE id=@id";
        cmd.Parameters.AddWithValue("@m", mapId);
        cmd.Parameters.AddWithValue("@x", x);
        cmd.Parameters.AddWithValue("@z", z);
        cmd.Parameters.AddWithValue("@t", Now());
        cmd.Parameters.AddWithValue("@id", playerId);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public void UpdatePosition(long playerId, int mapId, float x, float z)
        => UpdatePositionAsync(playerId, mapId, x, z).GetAwaiter().GetResult();

    public async Task UpdateProgressAsync(long playerId, int level, long exp)
    {
        await using var conn = await OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE player SET level=@l, exp=@e, updatedAt=@t WHERE id=@id";
        cmd.Parameters.AddWithValue("@l", level);
        cmd.Parameters.AddWithValue("@e", exp);
        cmd.Parameters.AddWithValue("@t", Now());
        cmd.Parameters.AddWithValue("@id", playerId);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public void UpdateProgress(long playerId, int level, long exp)
        => UpdateProgressAsync(playerId, level, exp).GetAwaiter().GetResult();

    public async Task<bool> AddItemAsync(long playerId, int tid, int num)
    {
        if (tid <= 0 || num <= 0) return false;

        await using var conn = await OpenAsync().ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO item_instance (id, ownerId, tid, num, strengthen, bound, affixes, updatedAt)
VALUES (@id, @owner, @tid, @num, 0, 0, NULL, @t)";
        cmd.Parameters.AddWithValue("@id", ItemIdGen.Next());
        cmd.Parameters.AddWithValue("@owner", playerId);
        cmd.Parameters.AddWithValue("@tid", tid);
        cmd.Parameters.AddWithValue("@num", num);
        cmd.Parameters.AddWithValue("@t", Now());
        return await cmd.ExecuteNonQueryAsync().ConfigureAwait(false) > 0;
    }

    public bool AddItem(long playerId, int tid, int num)
        => AddItemAsync(playerId, tid, num).GetAwaiter().GetResult();

    // ---------------------------------------------------------------- 统计

    public int PlayerCount => Count("player");
    public int AccountCount => Count("account");

    private int Count(string table)
    {
        try
        {
            using var conn = new MySqlConnection(_cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
        catch { return -1; }
    }

    /// <summary>M5-11 起数据走 DataService 直写，这里没有待落盘数据。</summary>
    public void Flush() { }

    public void Dispose() { }
}
