using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;

namespace Mmo.Server.Core.Base;

/// <summary>
/// 简单商店（金币购买）：<c>Configs/shop.json</c>。
/// <para>
/// P0 只有"扣金币 + 发货"：价格与数量都在配置里，Base 负责扣钱发货，
/// 发货失败自动退款（背包满这类情况不能吞金币）。
/// </para>
/// </summary>
public sealed class ShopConfig
{
    public List<ShopEntry> Items { get; set; } = new();

    private readonly Dictionary<int, ShopEntry> _index = new();

    public sealed class ShopEntry
    {
        public int Tid { get; set; }
        public int Price { get; set; }
        public int Num { get; set; } = 1;
        public string Desc { get; set; } = "";
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ShopConfig LoadFromFile(string path)
    {
        try
        {
            var cfg = JsonSerializer.Deserialize<ShopConfig>(File.ReadAllText(path), JsonOpts);
            if (cfg == null) return null;

            cfg.Index();
            Log.Info($"[shop] 载入 {cfg.Items.Count} 个商品：{path}");
            return cfg;
        }
        catch (Exception ex)
        {
            Log.Error($"[shop] 加载商品表 {path} 失败", ex);
            return null;
        }
    }

    public static ShopConfig Empty()
    {
        var cfg = new ShopConfig();
        cfg.Index();
        return cfg;
    }

    private void Index()
    {
        foreach (var e in Items)
        {
            if (e == null || e.Tid <= 0 || e.Price <= 0) continue;
            if (e.Num <= 0) e.Num = 1;
            _index[e.Tid] = e;
        }
    }

    public static string FindDefaultFile(string baseDir)
    {
        var candidates = new[]
        {
            Path.Combine(baseDir, "Configs", "shop.json"),
            Path.Combine(baseDir, "shop.json"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Configs", "shop.json")),
        };

        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        return null;
    }

    public ShopEntry Find(int tid) => _index.TryGetValue(tid, out var e) ? e : null;

    public ResShop ToResShop()
    {
        var list = new ShopItem[_index.Count];
        int i = 0;

        foreach (var e in _index.Values)
        {
            list[i++] = new ShopItem { Tid = e.Tid, Price = e.Price, Num = e.Num, Desc = e.Desc ?? "" };
        }

        return new ResShop { Code = ErrorCode.Ok, Items = list };
    }
}
