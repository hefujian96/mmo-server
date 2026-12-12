using System.Collections.Generic;
using Mmo.Game.Combat;
using Mmo.Game.World;

namespace Mmo.Game.Players;

/// <summary>
/// 玩家的**空间态**（Cell 侧）。
/// 背包/任务/金币不在这里——那是 Base 的事（Base/Cell 分离）。
/// </summary>
public sealed class PlayerEntity : ICombatEntity
{
    public long SessionEpoch;
    // ---------------- 身份 ----------------
    public long PlayerId;
    public long AccountId;
    public long WorldId { get; set; }
    public string Name { get; set; }

    /// <summary>重生代数：每次复活 +1，用于让旧定时器失效。</summary>
    public int Generation = 1;

    /// <summary>最后一次收到该玩家 RPC/心跳的时间（TickCount64），用于幽灵 TTL。</summary>
    public long LastSeenMs;

    // ---------------- 空间 ----------------
    public AoiNode Node;
    public float TargetX;
    public float TargetZ;
    public bool Moving;
    public float BaseSpeed = 12f;
    public float Dir;
    public float SpawnX;
    public float SpawnZ;

    // ---------------- 属性 ----------------
    public int Level { get; set; } = 1;
    public long Exp;
    public long ExpNext = 100;

    public int Hp { get; set; }
    public int MaxHp { get; set; }
    public int Mp { get; set; }
    public int MaxMp { get; set; }

    public int Attack { get; set; }
    public int Defense { get; set; }
    public float CritChance { get; set; } = 0.05f;
    public float CritMulti { get; set; } = 2.0f;
    public float HitChance { get; set; } = CombatSystem.DefaultHitChance;

    // ---------------- 战斗 ----------------
    public CombatState Combat { get; set; } = CombatState.Idle;
    public AuraContainer Auras { get; set; }
    public CastContext Cast;

    /// <summary>普攻/技能的公共冷却结束时间（ms）。</summary>
    public long GcdEndMs;

    /// <summary>每个技能的冷却结束时间（ms）。</summary>
    public readonly Dictionary<int, long> Cooldowns = new();

    /// <summary>下一次允许普攻的时间（ms）。</summary>
    public long NextMeleeMs;

    /// <summary>最后受到伤害的时间（ms），用于脱战判断。</summary>
    public long LastCombatMs;

    /// <summary>当前选中的目标。</summary>
    public long TargetWorldId;

    // ---------------- AOI ----------------
    /// <summary>我能看见的实体（WorldId）。</summary>
    public readonly HashSet<long> ViewSet = new();

    /// <summary>
    /// 能看见我的玩家实体。是 <see cref="ViewSet"/> 的逆向索引。
    /// <para>
    /// 存实体引用而不是 PlayerId：位置广播/LOD 分档每次都要读观察者的坐标，
    /// 存 id 的话每个 (观察者, 实体) 对都要再查一次 `_players` 字典（几十万次/秒）。
    /// </para>
    /// <para>约束：`B ∈ A.Observers ⇔ A ∈ B.ViewSet`。按引用相等。</para>
    /// </summary>
    public readonly HashSet<PlayerEntity> Observers = new();

    // ================================================================
    //  ICombatEntity
    // ================================================================

    public EntityKind Kind => EntityKind.Player;
    public int Faction => 0;
    public float X => Node.X;
    public float Z => Node.Z;
    public bool IsAlive => Combat != CombatState.Dead;

    /// <summary>移速受 Buff 影响。</summary>
    public float Speed => BaseSpeed * (1f + (Auras?.SpeedModifier() ?? 0f));

    /// <summary>按等级刷新基础属性。</summary>
    public void RecalcStats()
    {
        Attack = 10 + Level * 3;
        Defense = 2 + Level * 1;
    }
}

/// <summary>读条上下文。</summary>
public sealed class CastContext
{
    public int SkillId;
    public long TargetWorldId;
    public long StartMs;
    public long EndMs;

    /// <summary>TimerHeap 句柄（用于打断时取消）。</summary>
    public long TimerHandle;
}
