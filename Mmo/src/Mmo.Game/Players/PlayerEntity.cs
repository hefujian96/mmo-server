using System.Collections.Generic;
using Mmo.Game.Combat;
using Mmo.Game.World;

namespace Mmo.Game.Players;

/// <summary>
/// 场景内的玩家实体（Cell 侧的空间态）。
/// 背包/任务/金币等长期数据不在这里——那是 Base 的事。
/// </summary>
public sealed class PlayerEntity
{
    public long PlayerId;
    public long AccountId;
    public long WorldId;
    public string Name;
    public int Level;

    /// <summary>重生/重登后 +1，用于让旧定时器自动失效。</summary>
    public int Generation = 1;

    public AoiNode Node;

    // ---- 空间态 ----
    public float TargetX;
    public float TargetZ;
    public bool Moving;
    public float Speed = 12f;
    public float Dir;

    // ---- 生存态 ----
    public int Hp;
    public int MaxHp;
    public int Mp;
    public int MaxMp;
    public CombatState Combat = CombatState.Idle;

    /// <summary>当前可见的 worldId 集合。用于算 enter/leave 差分。</summary>
    public readonly HashSet<long> ViewSet = new();

    public float X => Node.X;
    public float Z => Node.Z;

    public bool IsAlive => CombatRules.IsAlive(Combat);
}
