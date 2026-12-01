using System;

namespace Mmo.Game.Combat;

/// <summary>
/// 伤害六阶段流水线。**纯函数**：不改任何实体状态，只吃参数出结果。
/// <para>
/// 为什么必须是纯函数：
/// ① 可单测（给定输入必得输出，随机数走 IRandom 可固定）
/// ② 可热更（公式改了不影响状态机）
/// ③ 可在战斗日志里完整重放
/// </para>
/// </summary>
public readonly struct DamageContext
{
    /// <summary>攻击方攻击力（已含 Aura 加成）。</summary>
    public float AttackPower { get; init; }

    /// <summary>防御方防御力（已含 Aura 加成）。</summary>
    public float Defense { get; init; }

    /// <summary>技能系数（1 = 100% 攻击力）。</summary>
    public float SkillCoef { get; init; }

    public float CritChance { get; init; }
    public float CritMulti { get; init; }

    /// <summary>命中率（0~1）。</summary>
    public float HitChance { get; init; }

    /// <summary>距离平方 / 射程平方（避免开方）。</summary>
    public float DistanceSq { get; init; }
    public float RangeSq { get; init; }

    public bool TargetAlive { get; init; }

    /// <summary>攻击方 Aura 修正（0.2 = +20%）。</summary>
    public float AttackerMod { get; init; }

    /// <summary>防御方受伤修正（0.2 = 多受 20%）。</summary>
    public float TargetTakenMod { get; init; }

    public IRandom Rng { get; init; }
}

public enum DamageOutcome : byte
{
    Hit = 0,
    Crit = 1,
    Miss = 2,
    OutOfRange = 3,
    Invalid = 4,
}

public readonly struct DamageResult
{
    public DamageOutcome Outcome { get; init; }
    public float Damage { get; init; }
    public bool IsCrit => Outcome == DamageOutcome.Crit;
    public bool Landed => Outcome is DamageOutcome.Hit or DamageOutcome.Crit;

    public static DamageResult Invalid => new() { Outcome = DamageOutcome.Invalid };
    public static DamageResult OutOfRange => new() { Outcome = DamageOutcome.OutOfRange };
    public static DamageResult Miss => new() { Outcome = DamageOutcome.Miss };
}

public static class DamagePipeline
{
    /// <summary>防御减伤曲线的常数。Defense / (Defense + K)。</summary>
    private const float ArmorK = 200f;

    public static DamageResult Compute(in DamageContext c)
    {
        // ① 合法性
        if (!c.TargetAlive) return DamageResult.Invalid;
        if (c.DistanceSq > c.RangeSq) return DamageResult.OutOfRange;

        // ② 命中（豁免/闪避）
        if (!c.Rng.Chance(c.HitChance)) return DamageResult.Miss;

        // ③ 暴击
        bool crit = c.Rng.Chance(c.CritChance);
        float critMul = crit ? c.CritMulti : 1f;

        // ④ 基础伤害
        float baseDmg = c.AttackPower * c.SkillCoef * critMul;

        // ⑤ 防御减伤
        float afterArmor = baseDmg * (1f - ArmorReduction(c.Defense));

        // ⑥ Aura 修正 + 下限
        float final = afterArmor * (1f + c.AttackerMod) * (1f + c.TargetTakenMod);
        if (final < 1f) final = 1f;

        return new DamageResult
        {
            Outcome = crit ? DamageOutcome.Crit : DamageOutcome.Hit,
            Damage = final,
        };
    }

    /// <summary>减伤比例 [0, 0.9)。永远留至少 10% 伤害，避免"完全免伤"。</summary>
    public static float ArmorReduction(float defense)
    {
        if (defense <= 0f) return 0f;
        float r = defense / (defense + ArmorK);
        return r > 0.9f ? 0.9f : r;
    }

    /// <summary>治疗量：固定值 + 攻击力系数，受治疗加成影响。</summary>
    public static int ComputeHeal(float baseValue, float attackPower, bool scaleByAttack, float healMod)
    {
        float v = scaleByAttack ? attackPower * baseValue : baseValue;
        v *= 1f + healMod;
        return v < 1f ? 1 : (int)v;
    }

    /// <summary>升级所需经验：逐级递增的简单曲线。</summary>
    public static long ExpToNext(int level) => 100L * level * level / 2 + 100L * level;
}
