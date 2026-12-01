using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using MySqlConnector;
using Mmo.Core.Diagnostics;
using Mmo.Game.Items;

namespace Mmo.Server.Data;

/// <summary>
/// 全量快照（M3）。
/// <para>
/// 每 10 分钟把在线玩家的 PlayerData 序列化进 <c>player_snapshot</c>。
/// 回档 = 最近快照 + 重放 item_log，所以快照不需要很频繁。
/// </para>
/// </summary>
public sealed class SnapshotService : IDisposable
{
    public const int IntervalMs = 10 * 60 * 1000;

    private readonly string _cs;
    private readonly Func<IEnumerable<PlayerData>> _provider;

    private Thread _thread;
    private volatile bool _running;
    private long _lastSnapshotMs;

    public SnapshotService(string connectionString, Func<IEnumerable<PlayerData>> provider)
    {
        _cs = connectionString;
        _provider = provider;
    }

    public long LastSnapshotMs => _lastSnapshotMs;
    public int LastCount { get; private set; }

    public void Start()
    {
        if (_running) return;
        _running = true;

        _thread = new Thread(Loop) { Name = "snapshot", IsBackground = true };
        _thread.Start();
    }

    private void Loop()
    {
        while (_running)
        {
            for (int i = 0; i < IntervalMs / 1000 && _running; i++)
                Thread.Sleep(1000);

            if (!_running) break;

            try { TakeSnapshot(); }
            catch (Exception ex) { Log.Warn($"[snapshot] failed: {ex.Message}"); }
        }
    }

    public int TakeSnapshot()
    {
        var players = _provider?.Invoke();
        if (players == null) return 0;

        string batchId = $"B{DateTimeOffset.UtcNow.ToUnixTimeSeconds():X}";

        using var conn = new MySqlConnection(_cs);
        conn.Open();
        using var tx = conn.BeginTransaction();

        int n = 0;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        foreach (var p in players)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO player_snapshot (batchId, playerId, payload, createdAt) VALUES (@b,@p,@d,@t)";
            cmd.Parameters.AddWithValue("@b", batchId);
            cmd.Parameters.AddWithValue("@p", p.PlayerId);
            cmd.Parameters.AddWithValue("@d", JsonSerializer.SerializeToUtf8Bytes(ToDto(p)));
            cmd.Parameters.AddWithValue("@t", now);
            cmd.ExecuteNonQuery();
            n++;
        }

        tx.Commit();

        LastCount = n;
        _lastSnapshotMs = now;
        Log.Info($"[snapshot] batch={batchId} players={n}");
        return n;
    }

    /// <summary>快照用 DTO（只存可恢复的字段）。</summary>
    private static SnapshotDto ToDto(PlayerData p)
    {
        var items = new List<ItemDto>();

        foreach (var it in p.Bag.All)
            items.Add(new ItemDto { Id = it.Id, Tid = it.Tid, Num = it.Num, St = it.Strengthen, Bd = it.Bound, Eq = 0 });

        foreach (var kv in p.Equip)
            items.Add(new ItemDto { Id = kv.Value.Id, Tid = kv.Value.Tid, Num = kv.Value.Num, St = kv.Value.Strengthen, Bd = kv.Value.Bound, Eq = (byte)kv.Key });

        return new SnapshotDto
        {
            PlayerId = p.PlayerId,
            AccountId = p.AccountId,
            Name = p.Name,
            Level = p.Level,
            Exp = p.Exp,
            Coin = p.Coin,
            Hp = p.Hp,
            MaxHp = p.MaxHp,
            Mp = p.Mp,
            MaxMp = p.MaxMp,
            MapId = p.MapId,
            X = p.X,
            Z = p.Z,
            Version = p.Version,
            Items = items,
        };
    }

    public sealed class SnapshotDto
    {
        public long PlayerId { get; set; }
        public long AccountId { get; set; }
        public string Name { get; set; } = "";
        public int Level { get; set; }
        public long Exp { get; set; }
        public long Coin { get; set; }
        public int Hp { get; set; }
        public int MaxHp { get; set; }
        public int Mp { get; set; }
        public int MaxMp { get; set; }
        public int MapId { get; set; }
        public float X { get; set; }
        public float Z { get; set; }
        public long Version { get; set; }
        public List<ItemDto> Items { get; set; } = new();
    }

    public sealed class ItemDto
    {
        public long Id { get; set; }
        public int Tid { get; set; }
        public int Num { get; set; }
        public int St { get; set; }
        public bool Bd { get; set; }
        public byte Eq { get; set; }
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(2000);
    }
}
