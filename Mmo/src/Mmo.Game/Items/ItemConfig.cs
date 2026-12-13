using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Mmo.Core.Diagnostics;

namespace Mmo.Game.Items;

public enum ItemType : byte
{
    Consumable = 1,
    Equip = 2,
    Material = 3,
    Quest = 4,
}

public enum EquipSlot : byte
{
    None = 0,
    Weapon = 1,
    Armor = 2,
    Helmet = 3,
    Boots = 4,
    Ring = 5,
}

/// <summary>物品模板（配置表）。</summary>
public sealed class ItemDef
{
    public int Tid { get; set; }
    public string Name { get; set; } = "";
    public ItemType Type { get; set; } = ItemType.Material;
    public int MaxStack { get; set; } = 1;
    public EquipSlot Slot { get; set; } = EquipSlot.None;
    public int Attack { get; set; }
    public int Defense { get; set; }
    public int Hp { get; set; }
    public int ReqLevel { get; set; } = 1;
    public bool BindOnPickup { get; set; }
    public bool DurablePickup { get; set; }
}

/// <summary>
/// 物品配置。和战斗配置一样走单文件 + 原子替换，方便热更。
/// </summary>
public sealed class ItemConfig
{
    public int Version { get; set; }
    public ItemDef[] Items { get; set; } = Array.Empty<ItemDef>();

    private readonly Dictionary<int, ItemDef> _index = new();

    public static readonly ItemConfig Empty = new();
    public static volatile ItemConfig Current = Empty;

    public ItemDef Get(int tid) => _index.TryGetValue(tid, out var v) ? v : null;

    public int Count => _index.Count;

    public int MaxStackOf(int tid) => Get(tid)?.MaxStack ?? 1;

    /// <summary>手动构建索引（单测/内存构造用；从文件加载会自动调用）。</summary>
    public ItemConfig Build()
    {
        Index();
        return this;
    }

    private void Index()
    {
        foreach (var i in Items) _index[i.Tid] = i;
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ItemConfig LoadFromFile(string path)
    {
        try
        {
            var cfg = JsonSerializer.Deserialize<ItemConfig>(File.ReadAllText(path), JsonOpts);
            if (cfg == null) return null;
            cfg.Index();
            return cfg;
        }
        catch (Exception ex)
        {
            Log.Error($"[config] 加载物品表 {path} 失败", ex);
            return null;
        }
    }

    public static string FindDefaultFile(string baseDir)
    {
        var candidates = new[]
        {
            Path.Combine(baseDir, "Configs", "items.json"),
            Path.Combine(baseDir, "items.json"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Configs", "items.json")),
        };

        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        return null;
    }
}
