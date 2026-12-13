using System;
using System.Collections.Generic;

namespace Mmo.Game.Combat;

public enum CombatEventType : byte
{
    Damage = 1,
    Heal = 2,
    AuraChanged = 3,
    Death = 4,
}

/// <summary>一条可广播的战斗事件。场景负责翻译成协议包。</summary>
public sealed class CombatEvent
{
    public CombatEventType Type;
    public long AttackerWorldId;
    public long TargetWorldId;
    public int Amount;
    public bool Crit;
    public bool Miss;
    public int SkillId;

    public int AuraId;
    public int Stacks;
    public int RemainMs;
    public bool Removed;
}

/// <summary>
/// 战斗结算。**只算单体**，AoE 的目标收集交给场景（它有九宫格）。
/// 这样战斗数值可以脱离场景单测。
/// </summary>
public static class CombatSystem
{
    public const float DefaultHitChance = 0.95f;

    public static float DistSq(ICombatEntity a, ICombatEntity b)
    {
        float dx = a.X - b.X;
        float dz = a.Z - b.Z;
        return dx * dx + dz * dz;
    }

    /// <summary>
    /// 结算一次伤害。
    /// <paramref name="skipRangeCheck"/> 用于 AoE 的次要目标（距离已由场景筛过）。
    /// </summary>
    public static DamageResult ApplyDamage(
        ICombatEntity attacker,
        ICombatEntity target,
        SkillDef skill,
        EffectDef effect,
        IRandom rng,
        List<CombatEvent> events,
        bool skipRangeCheck = false)
    {
        if (attacker == null || target == null || !target.IsAlive)
            return DamageResult.Invalid;

        var ctx = new DamageContext
        {
            AttackPower = attacker.Attack * (1f + attacker.Auras.AttackModifier()),
            Defense = target.Defense,
            SkillCoef = effect?.Value > 0f ? effect.Value : 1f,
            CritChance = attacker.CritChance,
            CritMulti = attacker.CritMulti,
            HitChance = attacker.HitChance,
            DistanceSq = skipRangeCheck ? 0f : DistSq(attacker, target),
            RangeSq = skipRangeCheck ? float.MaxValue : skill.Range * skill.Range,
            TargetAlive = true,
            AttackerMod = 0f,
            TargetTakenMod = target.Auras.DamageTakenModifier(),
            Rng = rng,
        };

        var result = DamagePipeline.Compute(ctx);

        if (result.Landed)
        {
            int dmg = (int)result.Damage;
            if (dmg < 1) dmg = 1;

            target.Hp -= dmg;
            if (target.Hp < 0) target.Hp = 0;

            events?.Add(new CombatEvent
            {
                Type = CombatEventType.Damage,
                AttackerWorldId = attacker.WorldId,
                TargetWorldId = target.WorldId,
                Amount = dmg,
                Crit = result.IsCrit,
                SkillId = skill?.Id ?? 0,
            });

            if (target.Hp == 0 && target.Combat != CombatState.Dead)
            {
                target.Combat = CombatState.Dead;
                events?.Add(new CombatEvent
                {
                    Type = CombatEventType.Death,
                    AttackerWorldId = attacker.WorldId,
                    TargetWorldId = target.WorldId,
                });
            }
        }
        else
        {
            events?.Add(new CombatEvent
            {
                Type = CombatEventType.Damage,
                AttackerWorldId = attacker.WorldId,
                TargetWorldId = target.WorldId,
                Miss = true,
                SkillId = skill?.Id ?? 0,
            });
        }

        return result;
    }

    public static int ApplyHeal(ICombatEntity caster, ICombatEntity target, EffectDef effect, List<CombatEvent> events)
    {
        if (caster == null || target == null || !target.IsAlive) return 0;

        int amount = DamagePipeline.ComputeHeal(
            effect?.Value > 0f ? effect.Value : 1f,
            caster.Attack, true, 0f);

        int before = target.Hp;
        target.Hp += amount;
        if (target.Hp > target.MaxHp) target.Hp = target.MaxHp;
        int real = target.Hp - before;

        if (real > 0)
        {
            events?.Add(new CombatEvent
            {
                Type = CombatEventType.Heal,
                AttackerWorldId = caster.WorldId,
                TargetWorldId = target.WorldId,
                Amount = real,
            });
        }

        return real;
    }

    public static void ApplyAura(ICombatEntity caster, ICombatEntity target, EffectDef effect,
                                 CombatConfig cfg, long nowMs, List<CombatEvent> events)
    {
        var def = cfg?.Aura(effect.AuraId);
        if (def == null || target == null) return;

        var change = target.Auras.Apply(def, caster?.WorldId ?? 0, nowMs, effect.Duration);
        events?.Add(new CombatEvent
        {
            Type = CombatEventType.AuraChanged,
            AttackerWorldId = caster?.WorldId ?? 0,
            TargetWorldId = target.WorldId,
            AuraId = change.AuraId,
            Stacks = change.Stacks,
            RemainMs = (int)Math.Min(int.MaxValue, change.RemainMs),
            Removed = false,
        });

        // 硬控立刻打断读条
        if (def.IsStun && target.Combat == CombatState.Casting)
            target.Combat = CombatState.Stunned;
    }

    public static void RemoveAura(ICombatEntity target, int auraId, List<CombatEvent> events)
    {
        if (target == null) return;
        var change = target.Auras.Remove(auraId);
        if (change.Removed)
        {
            events?.Add(new CombatEvent
            {
                Type = CombatEventType.AuraChanged,
                TargetWorldId = target.WorldId,
                AuraId = auraId,
                Removed = true,
            });
        }
    }

    /// <summary>
    /// 结算完成后刷新状态：死人 = Dead，被晕 = Stunned，否则回 Idle。
    /// </summary>
    public static void RefreshState(ICombatEntity e)
    {
        if (e == null) return;

        // 消费脏标记：下一次没有 Buff 变化时，场景可跳过这次刷新
        e.Auras?.ClearDirty();

        if (e.Hp <= 0)
        {
            e.Combat = CombatState.Dead;
            return;
        }

        if (e.Combat == CombatState.Dead) return;   // 等待复活流程

        e.Auras.GetControlState(out bool stunned, out bool silenced);
        if (stunned) e.Combat = CombatState.Stunned;
        else if (silenced) e.Combat = CombatState.Silenced;
        else if (e.Combat is CombatState.Stunned or CombatState.Silenced) e.Combat = CombatState.Idle;
    }
}
