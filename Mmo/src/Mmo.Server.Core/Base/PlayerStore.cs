using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Game.Items;
using Mmo.Shared.Messages;

namespace Mmo.Server.Core.Base;

public sealed class AccountRecord
{
    public long AccountId { get; set; }
    public string Name { get; set; }
    public long CreatedAt { get; set; }
}

public sealed class ItemRecord
{
    public long Id { get; set; }
    public int Tid { get; set; }
    public int Num { get; set; } = 1;
    public int Strengthen { get; set; }
    public bool Bound { get; set; }
}

public sealed class PlayerRecord
{
    public long PlayerId { get; set; }
    public long AccountId { get; set; }
    public string Name { get; set; }
    public int Job { get; set; }
    public int Level { get; set; } = 1;
    public long Exp { get; set; }
    public int Hp { get; set; } = 100;
    public int MaxHp { get; set; } = 100;
    public int Mp { get; set; } = 50;
    public int MaxMp { get; set; } = 50;
    public long Ucoin { get; set; }
    public int MapId { get; set; } = 1;
    public float X { get; set; }
    public float Z { get; set; }
    public long EquippedWeapon { get; set; }
    public List<ItemRecord> Items { get; set; } = new();
    public long UpdatedAt { get; set; }
}

/// <summary>
/// 玩家数据仓库。
/// <para>
/// <b>M1 的临时实现</b>：内存 + 单个 JSON 文件落盘。
/// 设计文档里 M1 是 MySQL 两张表，但本机数据库不可用（3306 密码未知、3307 实例已销毁），
/// 所以先用文件跑通链路。接口按将来换 MySQL 的形状设计，M3 替换实现即可。
/// </para>
/// </summary>
public sealed class FilePlayerStore : IPlayerStore
{
    private sealed class StoreFile
    {
        public Dictionary<long, AccountRecord> Accounts { get; set; } = new();
        public Dictionary<long, PlayerRecord> Players { get; set; } = new();
        public Dictionary<long, List<long>> AccountPlayers { get; set; } = new();
        public long NextPlayerId { get; set; } = 1001;
    }

    private readonly object _gate = new();
    private readonly StoreFile _data = new();
    private readonly string _path;
    private readonly Timer _saveTimer;
    private volatile bool _dirty;
    private volatile bool _disposed;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Kind => "file";

    public FilePlayerStore(string path, int autoSaveMs = 2000)
    {
        _path = path;
        Load();
        _saveTimer = new Timer(_ => { if (_dirty) Save(); }, null, autoSaveMs, autoSaveMs);
    }

    // ---------------------------------------------------------------- 文件

    private void Load()
    {
        if (!File.Exists(_path))
        {
            Log.Info($"[store] 无存档文件，新建：{_path}");
            return;
        }

        try
        {
            var json = File.ReadAllText(_path);
            var loaded = JsonSerializer.Deserialize<StoreFile>(json, JsonOpts);
            if (loaded != null)
            {
                _data.Accounts = loaded.Accounts ?? new();
                _data.Players = loaded.Players ?? new();
                _data.AccountPlayers = loaded.AccountPlayers ?? new();
                _data.NextPlayerId = loaded.NextPlayerId <= 0 ? 1001 : loaded.NextPlayerId;
            }
            Log.Info($"[store] 载入 {_data.Accounts.Count} 账号 / {_data.Players.Count} 角色");
        }
        catch (Exception ex)
        {
            Log.Error($"[store] 载入失败，从空库开始：{_path}", ex);
        }
    }

    public void Save()
    {
        if (_disposed) return;

        lock (_gate)
        {
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_data, JsonOpts));
                // 跨平台原子替换：
                //   Unix  → rename()，原子
                //   Windows → MoveFileEx(REPLACE_EXISTING)
                // 旧写法"先 Delete 再 Move"在两步之间崩溃会丢掉整个存档。
                File.Move(tmp, _path, overwrite: true);

                _dirty = false;
                Interlocked.Increment(ref Metrics.StoreSave);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref Metrics.StoreFail);
                Log.Error("[store] 落盘失败", ex);
            }
        }
    }

    public void Flush()
    {
        lock (_gate) _dirty = true;
        Save();
    }

    // ---------------------------------------------------------------- 账号/角色

    public AccountRecord GetOrCreateAccount(string name, out bool created)
    {
        lock (_gate)
        {
            var exist = _data.Accounts.Values.FirstOrDefault(a => a.Name == name);
            if (exist != null)
            {
                created = false;
                return exist;
            }

            long id = _data.NextPlayerId++;   // 账号 id 与角色 id 共用一个序列，简单够用
            var acc = new AccountRecord
            {
                AccountId = id,
                Name = name,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            _data.Accounts[id] = acc;
            _dirty = true;
            created = true;

            // 新账号自动创建一个角色（M1 不做建角界面）
            CreatePlayerInternal(acc);
            Log.Info($"[store] 新账号 {id}({name})，已自动创建角色");
            return acc;
        }
    }

    public PlayerRecord GetOrCreatePlayer(long accountId)
    {
        lock (_gate)
        {
            if (_data.AccountPlayers.TryGetValue(accountId, out var ids) && ids.Count > 0)
            {
                if (_data.Players.TryGetValue(ids[0], out var p)) return p;
            }

            if (!_data.Accounts.TryGetValue(accountId, out var acc)) return null;
            return CreatePlayerInternal(acc);
        }
    }

    private PlayerRecord CreatePlayerInternal(AccountRecord acc)
    {
        long pid = _data.NextPlayerId++;
        var p = new PlayerRecord
        {
            PlayerId = pid,
            AccountId = acc.AccountId,
            Name = "冒险者" + pid,
            Job = 1,
            MapId = 1,
            X = 0,
            Z = 0,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };

        _data.Players[pid] = p;
        if (!_data.AccountPlayers.TryGetValue(acc.AccountId, out var list))
            _data.AccountPlayers[acc.AccountId] = list = new List<long>();
        list.Add(pid);

        _dirty = true;
        return p;
    }

    public List<PlayerRecord> GetPlayersOfAccount(long accountId)
    {
        lock (_gate)
        {
            var result = new List<PlayerRecord>();
            if (_data.AccountPlayers.TryGetValue(accountId, out var ids))
            {
                foreach (var id in ids)
                    if (_data.Players.TryGetValue(id, out var p)) result.Add(p);
            }
            return result;
        }
    }

    public PlayerRecord GetPlayer(long playerId)
    {
        lock (_gate) return _data.Players.TryGetValue(playerId, out var p) ? p : null;
    }

    public PlayerRecord GetPlayerOfAccount(long accountId)
    {
        lock (_gate)
        {
            if (!_data.AccountPlayers.TryGetValue(accountId, out var ids) || ids.Count == 0) return null;
            return _data.Players.TryGetValue(ids[0], out var p) ? p : null;
        }
    }

    /// <summary>更新位置（下线/关服时调用）。</summary>
    public void UpdatePosition(long playerId, int mapId, float x, float z)
    {
        lock (_gate)
        {
            if (!_data.Players.TryGetValue(playerId, out var p)) return;
            p.MapId = mapId;
            p.X = x;
            p.Z = z;
            p.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _dirty = true;
        }
    }

    /// <summary>把物品加进背包（M1 只做内存 + 标记脏）。</summary>
    public void UpdateProgress(long playerId, int level, long exp)
    {
        if (_data.Players.TryGetValue(playerId, out var p))
        {
            p.Level = level;
            p.Exp = exp;
            p.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
    }

    public bool AddItem(long playerId, int tid, int num)
    {
        if (tid <= 0 || num <= 0) return false;

        lock (_gate)
        {
            if (!_data.Players.TryGetValue(playerId, out var p)) return false;

            p.Items.Add(new ItemRecord
            {
                Id = ItemIdGen.Next(),
                Tid = tid,
                Num = num,
            });
            p.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _dirty = true;
            return true;
        }
    }

    public int PlayerCount
    {
        get { lock (_gate) return _data.Players.Count; }
    }

    public int AccountCount
    {
        get { lock (_gate) return _data.Accounts.Count; }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _saveTimer.Dispose(); } catch { }
        Save();
    }
}
