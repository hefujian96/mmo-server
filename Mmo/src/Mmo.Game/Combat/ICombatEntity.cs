using Mmo.Game.World;

namespace Mmo.Game.Combat;

/// <summary>
/// 可参与战斗的实体。玩家和怪物都实现它，
/// 这样伤害/光环/仇恨的代码不需要区分"打的是谁"。
/// </summary>
public interface ICombatEntity
{
    long WorldId { get; }
    EntityKind Kind { get; }

    /// <summary>阵营：0 = 玩家，1 = 怪物。同阵营不互相攻击。</summary>
    int Faction { get; }

    int Level { get; }

    int Hp { get; set; }
    int MaxHp { get; }

    int Mp { get; set; }
    int MaxMp { get; }

    int Attack { get; }
    int Defense { get; }
    float CritChance { get; }
    float CritMulti { get; }
    float HitChance { get; }

    CombatState Combat { get; set; }
    AuraContainer Auras { get; }

    float X { get; }
    float Z { get; }

    bool IsAlive { get; }

    /// <summary>显示名（广播/日志用）。</summary>
    string Name { get; }
}
