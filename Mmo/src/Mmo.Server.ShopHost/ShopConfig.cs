using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;

namespace Mmo.Server.ShopHost;

/// <summary>
/// 商店配置（<c>Configs/shop.json</c>）：商品、单价、每次给多少、每日限购。
/// <para>从 Base 迁出来：商店属于"资产交易"，按服务划分判据应该独立（碰资产 + 需要订单/限购）。</para>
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

        /// <summary>每日限购份数（0 = 不限）。</summary>
        public int DailyLimit { get; set; }

        public string Desc { get; set; } = "";
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ShopConfig Load(string baseDir)
    {
        foreach (var path in Candidates(baseDir))
        {
            try
            {
                if (!File.Exists(path)) continue;
                var cfg = JsonSerializer.Deserialize<ShopConfig>(File.ReadAllText(path), JsonOpts);
                if (cfg == null) continue;
                cfg.Index();
                Log.Info($"[shop] 载入配置 {path}（{cfg.Items.Count} 个商品）");
                return cfg;
            }
            catch (Exception ex)
            {
                Log.Warn($"[shop] 读取配置 {path} 失败：{ex.Message}");
            }
        }

        var empty = new ShopConfig();
        empty.Index();
        return empty;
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

    private static IEnumerable<string> Candidates(string baseDir)
    {
        yield return Path.Combine(baseDir, "Configs", "shop.json");
        yield return Path.Combine(baseDir, "shop.json");
        yield return Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Configs", "shop.json"));
    }

    public ShopEntry Find(int tid) => _index.TryGetValue(tid, out var e) ? e : null;

    public IEnumerable<ShopEntry> All => _index.Values;

    /// <summary>商品列表；<paramref name="boughtToday"/> 是"今天已买份数"查询函数。</summary>
    public ResShop ToRes(Func<int, int> boughtToday)
    {
        var list = new List<ShopItem>(_index.Count);

        foreach (var e in _index.Values)
        {
            list.Add(new ShopItem
            {
                Tid = e.Tid,
                Price = e.Price,
                Num = e.Num,
                Desc = e.Desc ?? "",
                DailyLimit = e.DailyLimit,
                BoughtToday = boughtToday?.Invoke(e.Tid) ?? 0,
            });
        }

        return new ResShop { Code = ErrorCode.Ok, Items = list.ToArray() };
    }
}
