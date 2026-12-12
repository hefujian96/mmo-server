using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.Server.HomeHost;

/// <summary>
/// Home 服务：**家园（摆放 / 等级 / 拜访）**（端口 7214）。
///
/// <para>
/// 为什么独立而不是并进 Life：家园的读写模式是"一次看一整套布局 + 随机访客"，
/// 而且 P3 要支持"进入别人家园"（独立场景实例）；Life 只管外观/坐骑/宠物的装备状态。
/// 数据上两者完全不相交，拆开更清楚。
/// </para>
/// </summary>
public sealed class HomeService : IDisposable
{
    private readonly HomeConfig _cfg;
    private readonly HomeDb _db;
    private readonly RpcServer _rpc;

    private long _places;
    private long _visits;
    private long _dbFail;

    public HomeService(string connectionString, int port, HomeConfig cfg)
    {
        _cfg = cfg ?? new HomeConfig();
        _db = new HomeDb(connectionString);
        _rpc = new RpcServer("home", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose()
    {
        _rpc.Dispose();
        _db.Dispose();
    }

    public string Stats =>
        $"places={Interlocked.Read(ref _places)} visits={Interlocked.Read(ref _visits)} " +
        $"dbFail={Interlocked.Read(ref _dbFail)} furniture={_cfg.Furniture.Count}";

    private void Register()
    {
        _rpc.Register(RpcMethod.HomeInfo, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var (level, exp, visits) = _db.LoadMeta(pid);
            var placed = _db.LoadFurniture(pid);

            return Ok(BuildHome(pid, level, exp, visits, placed));
        });

        _rpc.Register(RpcMethod.HomePlace, env => HandlePlaceAsync(env));
        _rpc.Register(RpcMethod.HomeVisit, env => HandleVisitAsync(env));
    }

    /// <summary>摆放/移动家具：首次摆放给家园经验（重复摆放只改坐标）。</summary>
    private async Task<RpcEnvelope> HandlePlaceAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        var req = RpcCodec.Deserialize<ReqHomePlace>(env.Payload);

        var f = _cfg.FindFurniture(req.FurnitureId);
        if (f == null) return Ok(new ResHome { Code = ErrorCode.NotFound, Message = "家具不存在" });

        var (level, exp, visits) = _db.LoadMeta(pid);
        bool isNew = _db.PlaceFurniture(pid, req.FurnitureId, req.X, req.Z);

        if (isNew)
        {
            exp += f.Exp;
            int newLevel = _cfg.LevelOf(exp);
            if (newLevel != level)
            {
                level = newLevel;
                // 升级通知（走 Chat 推送总线）
                Notify(pid, $"家园升到 {level} 级");
            }

            if (!_db.SaveMeta(pid, level, exp)) Interlocked.Increment(ref _dbFail);
            Interlocked.Increment(ref _places);
        }

        var placed = _db.LoadFurniture(pid);

        return Ok(BuildHome(pid, level, exp, visits, placed, isNew ? $"已摆放 {f.Name}" : "位置已更新"));
    }

    /// <summary>拜访：看别人的家园布局（不写数据）。</summary>
    private async Task<RpcEnvelope> HandleVisitAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        var req = RpcCodec.Deserialize<ReqHomeVisit>(env.Payload);

        long target = req.TargetPid > 0 ? req.TargetPid : pid;

        var (level, exp, visits) = _db.LoadMeta(target);
        var placed = _db.LoadFurniture(target);

        // 主人名字从 Base 取（Base 是角色资料唯一来源）
        string ownerName = "";
        try
        {
            var stEnv = await RpcClient.For("base")
                .CallAsync(RpcMethod.PlayerStats, new RpcPlayerStatsReq { PlayerId = target },
                           opId: RpcCodec.MakeOpId(target, 0, ""))
                .ConfigureAwait(false);

            if (stEnv?.Payload != null)
            {
                var st = RpcCodec.Deserialize<RpcPlayerStatsResp>(stEnv.Payload);
                if (st.Code == ErrorCode.Ok) ownerName = st.Name;
            }
        }
        catch (Exception ex) { Log.Warn($"[home] 查主人资料失败 pid={target}: {ex.Message}"); }

        if (target != pid) Interlocked.Increment(ref _visits);

        return Ok(new ResHomeVisit
        {
            Code = ErrorCode.Ok,
            OwnerPid = target,
            OwnerName = ownerName,
            Level = level,
            Exp = exp,
            NextExp = _cfg.NextExp(level),
            Furniture = BuildItems(placed),
            Message = target == pid ? "这是你自己的家园" : $"参观 {ownerName} 的家园",
        });
    }

    private ResHome BuildHome(long pid, int level, long exp, int visits,
                              List<(int id, float x, float z)> placed, string message = "")
        => new()
        {
            Code = ErrorCode.Ok,
            Level = level,
            Exp = exp,
            NextExp = _cfg.NextExp(level),
            Visits = visits,
            Furniture = BuildItems(placed),
            Message = message ?? "",
        };

    private static HomeItem[] BuildItems(List<(int id, float x, float z)> placed)
    {
        var list = new List<HomeItem>(placed.Count);
        foreach (var (id, x, z) in placed)
            list.Add(new HomeItem { FurnitureId = id, X = x, Z = z });

        return list.ToArray();
    }

    private static void Notify(long pid, string text)
    {
        try
        {
            var body = RpcCodec.Serialize(new ResNotify { Kind = NotifyKind.HomeLevelUp, Text = text });

            _ = RpcClient.For("chat").PostAsync(RpcMethod.ChatPush, new RpcChatPush
            {
                PlayerId = pid,
                MsgId = Msg.ResNotify,
                Body = body,
            });
        }
        catch (Exception ex) { Log.Debug($"[home] 通知失败 pid={pid}: {ex.Message}"); }
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}

// =====================================================================
//  配置
// =====================================================================

public sealed class HomeConfig
{
    public List<LevelEntry> Levels { get; set; } = new();
    public List<FurnitureEntry> Furniture { get; set; } = new();

    public sealed class LevelEntry
    {
        public int Level { get; set; }
        public long Exp { get; set; }
    }

    public sealed class FurnitureEntry
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public long Exp { get; set; }
        public int Slot { get; set; }
    }

    private readonly Dictionary<int, FurnitureEntry> _index = new();
    private List<LevelEntry> _levels = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static HomeConfig Load(string baseDir)
    {
        foreach (var path in Candidates(baseDir))
        {
            try
            {
                if (!File.Exists(path)) continue;
                var cfg = JsonSerializer.Deserialize<HomeConfig>(File.ReadAllText(path), JsonOpts);
                if (cfg == null) continue;
                cfg.Index();
                Log.Info($"[home] 载入配置 {path}（{cfg.Furniture.Count} 件家具 / {cfg._levels.Count} 级）");
                return cfg;
            }
            catch (Exception ex) { Log.Warn($"[home] 读取配置 {path} 失败：{ex.Message}"); }
        }

        var empty = new HomeConfig();
        empty.Index();
        return empty;
    }

    private void Index()
    {
        foreach (var f in Furniture)
        {
            if (f == null || f.Id <= 0) continue;
            _index[f.Id] = f;
        }

        _levels = Levels.Where(l => l != null && l.Level > 0).OrderBy(l => l.Level).ToList();
        if (_levels.Count == 0) _levels.Add(new LevelEntry { Level = 1, Exp = 0 });
    }

    private static IEnumerable<string> Candidates(string baseDir)
    {
        yield return Path.Combine(baseDir, "Configs", "home.json");
        yield return Path.Combine(baseDir, "home.json");
        yield return Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Configs", "home.json"));
    }

    public FurnitureEntry FindFurniture(int id) => _index.TryGetValue(id, out var f) ? f : null;

    public int LevelOf(long exp)
    {
        int level = 1;
        foreach (var l in _levels)
            if (exp >= l.Exp) level = l.Level;

        return level;
    }

    public long NextExp(int level)
    {
        foreach (var l in _levels)
            if (l.Level > level) return l.Exp;

        return 0;
    }
}

// =====================================================================
//  数据
// =====================================================================

public sealed class HomeDb : IDisposable
{
    private readonly string _cs;

    public HomeDb(string connectionString) => _cs = connectionString;

    public void Dispose() { }

    private MySqlConnection Open()
    {
        var conn = new MySqlConnection(_cs);
        conn.Open();
        return conn;
    }

    public (int level, long exp, int visits) LoadMeta(long pid)
    {
        try
        {
            using var conn = Open();

            using (var ins = conn.CreateCommand())
            {
                ins.CommandText = @"INSERT INTO player_home (pid,level,exp,visits) VALUES (@p,1,0,0)
ON DUPLICATE KEY UPDATE visits=visits";
                ins.Parameters.AddWithValue("@p", pid);
                ins.ExecuteNonQuery();
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT level,exp,visits FROM player_home WHERE pid=@p";
            cmd.Parameters.AddWithValue("@p", pid);

            using var r = cmd.ExecuteReader();
            if (r.Read()) return (r.GetInt32(0), r.GetInt64(1), r.GetInt32(2));
        }
        catch (Exception ex) { Log.Warn($"[home] LoadMeta 失败 pid={pid}：{ex.Message}"); }

        return (1, 0, 0);
    }

    public bool SaveMeta(long pid, int level, long exp)
    {
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE player_home SET level=@l, exp=@e WHERE pid=@p";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@l", level);
            cmd.Parameters.AddWithValue("@e", exp);
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"[home] SaveMeta 失败 pid={pid}", ex);
            return false;
        }
    }

    /// <summary>摆放家具。返回 true = 首次摆放（要给经验），false = 只是移动位置。</summary>
    public bool PlaceFurniture(long pid, int furnitureId, float x, float z)
    {
        try
        {
            using var conn = Open();

            int exists;
            using (var q = conn.CreateCommand())
            {
                q.CommandText = "SELECT COUNT(*) FROM home_furniture WHERE pid=@p AND furnitureId=@f";
                q.Parameters.AddWithValue("@p", pid);
                q.Parameters.AddWithValue("@f", furnitureId);
                exists = Convert.ToInt32(q.ExecuteScalar());
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO home_furniture (pid,furnitureId,x,z) VALUES (@p,@f,@x,@z)
ON DUPLICATE KEY UPDATE x=VALUES(x), z=VALUES(z)";
            cmd.Parameters.AddWithValue("@p", pid);
            cmd.Parameters.AddWithValue("@f", furnitureId);
            cmd.Parameters.AddWithValue("@x", x);
            cmd.Parameters.AddWithValue("@z", z);
            cmd.ExecuteNonQuery();

            return exists == 0;
        }
        catch (Exception ex)
        {
            Log.Error($"[home] PlaceFurniture 失败 pid={pid}", ex);
            return false;
        }
    }

    public List<(int id, float x, float z)> LoadFurniture(long pid)
    {
        var list = new List<(int, float, float)>();

        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT furnitureId,x,z FROM home_furniture WHERE pid=@p ORDER BY furnitureId";
            cmd.Parameters.AddWithValue("@p", pid);

            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetInt32(0), (float)r.GetDouble(1), (float)r.GetDouble(2)));
        }
        catch (Exception ex) { Log.Warn($"[home] LoadFurniture 失败 pid={pid}：{ex.Message}"); }

        return list;
    }
}
