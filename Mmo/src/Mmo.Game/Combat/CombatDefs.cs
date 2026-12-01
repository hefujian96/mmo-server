using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Mmo.Core.Diagnostics;

namespace Mmo.Game.Combat;

// =====================================================================
//  枚举
// =====================================================================

public enum TargetType : byte
{
    Single = 0,
    Cone = 1,
    Circle = 2,
    Self = 3,
}

public enum EffectType : byte
{
    Damage = 1,
    Heal = 2,
    ApplyAura = 3,
    RemoveAura = 4,
    Summon = 5,
    Teleport = 6,
    Knockback = 7,
    TriggerSkill = 8,
}

public enum AuraStackMode : byte
{
    /// <summary>叠加时刷新持续时间，层数不变（多数 Buff）。</summary>
    Refresh = 0,
    /// <summary>层数累加，时间刷新（流血/破甲）。</summary>
    Stack = 1,
    /// <summary>各自独立计时（多个来源的 DoT）。</summary>
    Independent = 2,
}

public enum CastInterruptReason : byte
{
    None = 0,
    Damaged = 1,
    Stunned = 2,
    Moved = 3,
    Silenced = 4,
    Dead = 5,
    Unknown = 255,
}

public enum AiState : byte
{
    Idle = 0,
    Chase = 1,
    Attack = 2,
    Return = 3,
    Dead = 4,
}

// =====================================================================
//  配置定义（M2 用 JSON；M2 末尾接热更，M3 可换二进制）
// =====================================================================

/// <summary>技能定义。技能 = 效果原子列表，靠配表扩展而不是写代码。</summary>
public sealed class SkillDef
{
    public int Id { get; set; }
    public string Name { get; set; } = "";

    /// <summary>0 = 瞬发。</summary>
    public float CastTime { get; set; }

    public float Cooldown { get; set; }
    public float Range { get; set; } = 5f;
    public TargetType Target { get; set; } = TargetType.Single;

    /// <summary>按顺序执行。</summary>
    public int[] EffectIds { get; set; } = Array.Empty<int>();

    public int CostMp { get; set; }

    /// <summary>是否是普通攻击（走 AttackInterval 而不是 Cooldown）。</summary>
    public bool IsMelee { get; set; }
}

public sealed class EffectDef
{
    public int Id { get; set; }
    public EffectType Type { get; set; }

    /// <summary>伤害/治疗系数（乘以攻击力或固定值，见 ScaleByAttack）。</summary>
    public float Value { get; set; }

    public bool ScaleByAttack { get; set; } = true;

    /// <summary>AoE 半径（0 = 单体）。</summary>
    public float Radius { get; set; }

    public int MaxTargets { get; set; } = 1;

    /// <summary>ApplyAura / RemoveAura 用。</summary>
    public int AuraId { get; set; }

    /// <summary>持续秒数（覆盖 AuraDef.Duration 时 &gt; 0）。</summary>
    public float Duration { get; set; }
}

public sealed class AuraDef
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public float Duration { get; set; } = 10f;
    public int MaxStacks { get; set; } = 1;
    public AuraStackMode StackMode { get; set; } = AuraStackMode.Refresh;
    public bool IsDebuff { get; set; }

    /// <summary>硬控：施加时打断读条，且不可移动/施法。</summary>
    public bool IsStun { get; set; }

    public bool IsSilence { get; set; }

    /// <summary>攻击力百分比修正（0.2 = +20%）。</summary>
    public float AttackPowerMod { get; set; }

    /// <summary>受到伤害百分比修正（0.2 = 多受 20%）。</summary>
    public float DamageTakenMod { get; set; }

    /// <summary>移速百分比修正（-0.5 = 减速 50%）。</summary>
    public float SpeedMod { get; set; }

    /// <summary>周期效果（DoT / HoT），0 = 无。</summary>
    public int TickEffectId { get; set; }

    public float TickInterval { get; set; }
}

public sealed class MonsterTemplate
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Level { get; set; } = 1;
    public int MaxHp { get; set; } = 100;
    public int Attack { get; set; } = 10;
    public int Defense { get; set; } = 0;
    public float CritChance { get; set; }
    public float Speed { get; set; } = 4f;
    public float AttackRange { get; set; } = 2.5f;
    public float AggroRange { get; set; } = 12f;
    public float AttackInterval { get; set; } = 2f;
    public float LeashRange { get; set; } = 40f;
    public int Exp { get; set; } = 10;
    public int DropTableId { get; set; }
    public int MeleeSkillId { get; set; }
}

public sealed class DropEntry
{
    public int Tid { get; set; }
    public int MinNum { get; set; } = 1;
    public int MaxNum { get; set; } = 1;
    /// <summary>0~1 的概率。</summary>
    public float Chance { get; set; } = 1f;
}

public sealed class DropTable
{
    public int Id { get; set; }
    public DropEntry[] Entries { get; set; } = Array.Empty<DropEntry>();
    /// <summary>保底：至少掉一件（即使概率都没中）。</summary>
    public bool Guaranteed { get; set; }
}

public sealed class MonsterSpawn
{
    public int MapId { get; set; } = 1;
    public int TemplateId { get; set; }
    public float X { get; set; }
    public float Z { get; set; }
    public float Radius { get; set; } = 5f;
    public int MaxCount { get; set; } = 1;
    public int RespawnSec { get; set; } = 30;
}

// =====================================================================
//  配置集合 + 加载
// =====================================================================

/// <summary>
/// 全部战斗配置。**单文件加载**，方便原子替换做热更。
/// </summary>
public sealed class CombatConfig
{
    public int Version { get; set; }
    public SkillDef[] Skills { get; set; } = Array.Empty<SkillDef>();
    public EffectDef[] Effects { get; set; } = Array.Empty<EffectDef>();
    public AuraDef[] Auras { get; set; } = Array.Empty<AuraDef>();
    public MonsterTemplate[] Monsters { get; set; } = Array.Empty<MonsterTemplate>();
    public DropTable[] Drops { get; set; } = Array.Empty<DropTable>();
    public MonsterSpawn[] Spawns { get; set; } = Array.Empty<MonsterSpawn>();

    private readonly Dictionary<int, SkillDef> _skills = new();
    private readonly Dictionary<int, EffectDef> _effects = new();
    private readonly Dictionary<int, AuraDef> _auras = new();
    private readonly Dictionary<int, MonsterTemplate> _monsters = new();
    private readonly Dictionary<int, DropTable> _drops = new();

    public static readonly CombatConfig Empty = new();

    /// <summary>可选：配置热更时替换。读方拿到的总是完整对象（引用替换是原子的）。</summary>
    public static volatile CombatConfig Current = Empty;

    public SkillDef Skill(int id) => _skills.TryGetValue(id, out var v) ? v : null;
    public EffectDef Effect(int id) => _effects.TryGetValue(id, out var v) ? v : null;
    public AuraDef Aura(int id) => _auras.TryGetValue(id, out var v) ? v : null;
    public MonsterTemplate Monster(int id) => _monsters.TryGetValue(id, out var v) ? v : null;
    public DropTable Drop(int id) => _drops.TryGetValue(id, out var v) ? v : null;

    public int SkillCount => _skills.Count;
    public int EffectCount => _effects.Count;
    public int AuraCount => _auras.Count;
    public int MonsterCount => _monsters.Count;

    /// <summary>手动构建索引（单测/内存构造用；从文件加载会自动调用）。</summary>
    public CombatConfig Build()
    {
        Index();
        return this;
    }

    private void Index()
    {
        foreach (var x in Skills) _skills[x.Id] = x;
        foreach (var x in Effects) _effects[x.Id] = x;
        foreach (var x in Auras) _auras[x.Id] = x;
        foreach (var x in Monsters) _monsters[x.Id] = x;
        foreach (var x in Drops) _drops[x.Id] = x;
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>从文件加载。失败返回 null（调用方保留旧配置）。</summary>
    public static CombatConfig LoadFromFile(string path)
    {
        try
        {
            var json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<CombatConfig>(json, JsonOpts);
            if (cfg == null) return null;
            cfg.Index();
            return cfg;
        }
        catch (Exception ex)
        {
            Log.Error($"[config] 加载 {path} 失败", ex);
            return null;
        }
    }

    /// <summary>从目录找 combat.json。</summary>
    public static string FindDefaultFile(string baseDir)
    {
        var candidates = new[]
        {
            Path.Combine(baseDir, "Configs", "combat.json"),
            Path.Combine(baseDir, "combat.json"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Configs", "combat.json")),
        };

        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        return null;
    }
}
