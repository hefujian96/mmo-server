using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;

namespace Mmo.Server.DungeonHost;

/// <summary>
/// 副本配置（<c>Configs/dungeons.json</c>）。
/// <para>
/// P2 的"副本实例"= **预声明的副本地图线**（SceneHost 的 MMO_SCENE_LINES 里加 <c>2:0</c> 这类线），
/// 进本走现有进图流程（网关→Line 按 mapId 分配线路），
/// Dungeon 服务只负责：日限、可进次数、结算奖励。
/// 按队伍动态开实例（每队一张独立的图）是下一步，需要在 Scene 侧加动态 lane。
/// </para>
/// </summary>
public sealed class DungeonConfig
{
    public List<DungeonEntry> Dungeons { get; set; } = new();

    private readonly Dictionary<int, DungeonEntry> _index = new();

    public sealed class DungeonEntry
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string Desc { get; set; } = "";

        /// <summary>副本地图 id（必须在 Scene 的 MMO_SCENE_LINES 里注册）。</summary>
        public int MapId { get; set; }

        /// <summary>每日可进次数。</summary>
        public int DailyLimit { get; set; } = 2;

        public int MinLevel { get; set; } = 1;

        public long RewardCoin { get; set; }
        public long RewardExp { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static DungeonConfig Load(string baseDir)
    {
        foreach (var path in Candidates(baseDir))
        {
            try
            {
                if (!File.Exists(path)) continue;
                var cfg = JsonSerializer.Deserialize<DungeonConfig>(File.ReadAllText(path), JsonOpts);
                if (cfg == null) continue;
                cfg.Index();
                Log.Info($"[dungeon] 载入配置 {path}（{cfg.Dungeons.Count} 个副本）");
                return cfg;
            }
            catch (Exception ex) { Log.Warn($"[dungeon] 读取配置 {path} 失败：{ex.Message}"); }
        }

        var empty = new DungeonConfig();
        empty.Index();
        return empty;
    }

    private void Index()
    {
        foreach (var d in Dungeons)
        {
            if (d == null || d.Id <= 0 || d.MapId <= 0) continue;
            if (d.DailyLimit <= 0) d.DailyLimit = 1;
            _index[d.Id] = d;
        }
    }

    private static IEnumerable<string> Candidates(string baseDir)
    {
        yield return Path.Combine(baseDir, "Configs", "dungeons.json");
        yield return Path.Combine(baseDir, "dungeons.json");
        yield return Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Configs", "dungeons.json"));
    }

    public DungeonEntry Find(int id) => _index.TryGetValue(id, out var d) ? d : null;

    public IEnumerable<DungeonEntry> All => _index.Values;

    public ResDungeonList ToRes(Func<int, (int used, int settled)> progress)
    {
        var list = new List<DungeonInfo>(_index.Count);

        foreach (var d in _index.Values)
        {
            var (used, settled) = progress?.Invoke(d.Id) ?? (0, 0);

            list.Add(new DungeonInfo
            {
                Id = d.Id,
                Name = d.Name ?? "",
                Desc = d.Desc ?? "",
                MapId = d.MapId,
                DailyLimit = d.DailyLimit,
                UsedToday = used,
                Remaining = Math.Max(0, d.DailyLimit - used),
                RewardCoin = d.RewardCoin,
                RewardExp = d.RewardExp,
                MinLevel = d.MinLevel,
                PendingSettle = Math.Max(0, used - settled),
            });
        }

        return new ResDungeonList { Code = ErrorCode.Ok, Dungeons = list.ToArray() };
    }
}
