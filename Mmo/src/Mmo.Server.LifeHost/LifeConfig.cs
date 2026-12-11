using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;

namespace Mmo.Server.LifeHost;

/// <summary>
/// Life 配置（<c>Configs/life.json</c>）：时装 / 坐骑 / 宠物 / 图鉴。
/// <para>
/// P1 只有"解锁 + 装备"：每个条目对应一张**解锁券**（TicketTid），
/// 玩家背包里有券才能解锁 —— 这样解锁也走 Base 的资产扣减，不会凭空变出外观。
/// </para>
/// </summary>
public sealed class LifeConfig
{
    public List<LifeEntry> Items { get; set; } = new();

    private readonly Dictionary<(int kind, int itemId), LifeEntry> _index = new();

    public sealed class LifeEntry
    {
        /// <summary>1 = 时装，2 = 坐骑，3 = 宠物。</summary>
        public int Kind { get; set; }

        public int ItemId { get; set; }
        public string Name { get; set; } = "";
        public string Desc { get; set; } = "";

        /// <summary>解锁需要的券 tid（背包里要有 1 张）。</summary>
        public int TicketTid { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static LifeConfig Load(string baseDir)
    {
        foreach (var path in Candidates(baseDir))
        {
            try
            {
                if (!File.Exists(path)) continue;
                var cfg = JsonSerializer.Deserialize<LifeConfig>(File.ReadAllText(path), JsonOpts);
                if (cfg == null) continue;
                cfg.Index();
                Log.Info($"[life] 载入配置 {path}（{cfg.Items.Count} 个条目）");
                return cfg;
            }
            catch (Exception ex) { Log.Warn($"[life] 读取配置 {path} 失败：{ex.Message}"); }
        }

        var empty = new LifeConfig();
        empty.Index();
        return empty;
    }

    private void Index()
    {
        foreach (var e in Items)
        {
            if (e == null || e.Kind <= 0 || e.ItemId <= 0) continue;
            _index[(e.Kind, e.ItemId)] = e;
        }
    }

    private static IEnumerable<string> Candidates(string baseDir)
    {
        yield return Path.Combine(baseDir, "Configs", "life.json");
        yield return Path.Combine(baseDir, "life.json");
        yield return Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Configs", "life.json"));
    }

    public LifeEntry Find(int kind, int itemId) => _index.TryGetValue((kind, itemId), out var e) ? e : null;

    public IEnumerable<LifeEntry> All => _index.Values;

    /// <summary>组装返回：玩家已解锁的（owned）+ 当前装备的。</summary>
    public ResLife ToRes(HashSet<(int kind, int itemId)> owned, Dictionary<int, int> equipped)
    {
        var list = new List<LifeItem>(_index.Count);

        foreach (var e in _index.Values)
        {
            bool isOwned = owned != null && owned.Contains((e.Kind, e.ItemId));
            bool isEquipped = equipped != null && equipped.TryGetValue(e.Kind, out int cur) && cur == e.ItemId;

            list.Add(new LifeItem
            {
                Kind = e.Kind,
                ItemId = e.ItemId,
                Name = e.Name ?? "",
                Desc = e.Desc ?? "",
                Owned = isOwned,
                Equipped = isEquipped,
                TicketTid = e.TicketTid,
            });
        }

        return new ResLife { Code = ErrorCode.Ok, Items = list.ToArray() };
    }
}
