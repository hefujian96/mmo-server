using System;
using Mmo.Game.Combat;

namespace Mmo.Game.World;

/// <summary>
/// 怪物实例。
/// <para>
/// AI 是状态机：Idle → Chase → Attack → Return → Dead。
/// 每帧只跑一部分怪（按 worldId 取模分批），峰值 CPU 降 4 倍。
/// </para>
/// </summary>
public sealed class MonsterEntity : ICombatEntity
{
    // ---------------- 身份 ----------------
    public long WorldId { get; set; }
    public int TemplateId;
    public MonsterTemplate Template;

    /// <summary>来自哪条刷新点（用于重生）。</summary>
    public int SpawnPointIndex;

    // ---------------- 空间 ----------------
    public AoiNode Node;
    public float SpawnX;
    public float SpawnZ;
    public float Dir;
    public bool Moving;
    public float MoveTargetX;
    public float MoveTargetZ;

    // ---------------- 属性 ----------------
    public int Hp { get; set; }
    public int MaxHp { get; private set; }
    public int Mp { get; set; }
    public int MaxMp => 0;

    public int Level => Template?.Level ?? 1;
    public int Attack => Template?.Attack ?? 1;
    public int Defense => Template?.Defense ?? 0;
    public float CritChance => Template?.CritChance ?? 0f;
    public float CritMulti => 2f;
    public float HitChance => CombatSystem.DefaultHitChance;

    public string Name => Template?.Name ?? "怪物";
    public EntityKind Kind => EntityKind.Monster;
    public int Faction => 1;

    // ---------------- 战斗 ----------------
    public CombatState Combat { get; set; } = CombatState.Idle;
    public AuraContainer Auras { get; set; }

    public AiState Ai = AiState.Idle;
    public long TargetWorldId;

    /// <summary>下一次允许攻击的时间（ms）。</summary>
    public long NextAttackMs;

    /// <summary>
    /// 下一次允许"找目标"的时间（ms）。
    /// <para>
    /// 同屏几百人时，每只 idle 怪每次 AI tick 都做 Query9 + 遍历全部候选，
    /// 成本是 O(怪物数 × 同屏人数)。加冷却 + 按 worldId 错峰后降到 1/3~1/5。
    /// </para>
    /// </summary>
    public long NextSearchMs;

    /// <summary>死亡后重生的时间（ms）；0 = 未安排。</summary>
    public long RespawnAtMs;

    /// <summary>脱战计时：多久没挨打就回城。</summary>
    public long LastCombatMs;

    public float X => Node.X;
    public float Z => Node.Z;
    public bool IsAlive => Combat != CombatState.Dead;

    // ---------------- 广播去重 ----------------
    // 上次广播出去的状态；用于"2Hz + 有变化才发"，静止/满血怪不占带宽。
    public int LastSentHp = int.MinValue;
    public byte LastSentAi = byte.MaxValue;
    public long LastSentTarget = -1;
    public float LastSentX = float.NaN;
    public float LastSentZ = float.NaN;

    public void Init(MonsterTemplate tpl, int hp)
    {
        Template = tpl;
        MaxHp = tpl.MaxHp;
        Hp = hp;
        Auras = new AuraContainer(CombatConfig.Current) { Owner = this };
        Combat = CombatState.Idle;
        Ai = AiState.Idle;
    }

    public void ResetHp()
    {
        Hp = MaxHp;
        Combat = CombatState.Idle;
        Ai = AiState.Idle;
        TargetWorldId = 0;
        Auras.Clear();

        // 重生后强制再广播一次完整状态
        LastSentHp = int.MinValue;
    }

    /// <summary>是否在巡逻锚点附近（用于 Return 判定）。</summary>
    public bool AtSpawn => DistanceSq(X, Z, SpawnX, SpawnZ) <= 1f;

    public static float DistanceSq(float ax, float az, float bx, float bz)
    {
        float dx = ax - bx;
        float dz = az - bz;
        return dx * dx + dz * dz;
    }
}

/// <summary>地面上的掉落物。</summary>
public sealed class DropEntity
{
    public long WorldId { get; set; }
    public AoiNode Node;

    public int Tid;
    public int Num;

    /// <summary>掉落物就是物品实例。</summary>
    public long InstanceId;

    /// <summary>归属玩家（0 = 无归属，谁都能捡）。</summary>
    public long OwnerPlayerId;

    /// <summary>过期时间（ms），到期自动消失。</summary>
    public long ExpireMs;

    public float X => Node.X;
    public float Z => Node.Z;
}
