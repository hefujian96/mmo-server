using System;
using System.Collections.Generic;

namespace Mmo.Game.Combat;

public enum CombatState : byte
{
    Idle = 0,
    Casting = 1,
    Channeling = 2,
    Stunned = 3,
    Silenced = 4,
    Dead = 5,
}

/// <summary>
/// 战斗状态裁决表。**服务端唯一权威**，任何技能/系统都必须先问这里。
/// 放在一处，避免"眩晕的人放出技能"这类 bug 散落各处。
/// </summary>
public static class CombatRules
{
    public static bool CanMove(CombatState s)
        => s is CombatState.Idle or CombatState.Silenced;

    public static bool CanCast(CombatState s)
        => s is CombatState.Idle;

    public static bool CanMelee(CombatState s)
        => s is CombatState.Idle;

    public static bool CanBeAttacked(CombatState s) => s != CombatState.Dead;

    public static bool IsAlive(CombatState s) => s != CombatState.Dead;

    /// <summary>Buff 只给同阵营，Debuff 只给敌对阵营。</summary>
    public static bool CanApplyAura(int casterFaction, int targetFaction, bool isDebuff)
        => isDebuff ? targetFaction != casterFaction : targetFaction == casterFaction;
}
