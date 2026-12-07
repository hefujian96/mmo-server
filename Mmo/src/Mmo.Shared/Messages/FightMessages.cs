using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

// ============================ Fight ============================

/// <summary>释放技能。TargetWorldId = 0 表示无需目标（自身/地面）。</summary>
[ProtoContract]
public sealed class ReqCast : IMessage
{
    [ProtoMember(1)] public int SkillId { get; set; }
    [ProtoMember(2)] public long TargetWorldId { get; set; }
}

[ProtoContract]
public sealed class ResCast : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public int SkillId { get; set; }
    [ProtoMember(3)] public long TargetWorldId { get; set; }
}

/// <summary>读条开始，客户端据此播动作条。</summary>
[ProtoContract]
public sealed class ResCastStart : IMessage
{
    [ProtoMember(1)] public long CasterWorldId { get; set; }
    [ProtoMember(2)] public int SkillId { get; set; }
    [ProtoMember(3)] public long TargetWorldId { get; set; }
    [ProtoMember(4)] public int CastTimeMs { get; set; }
}

[ProtoContract]
public sealed class ResCastInterrupt : IMessage
{
    [ProtoMember(1)] public long CasterWorldId { get; set; }
    [ProtoMember(2)] public int SkillId { get; set; }
    [ProtoMember(3)] public byte Reason { get; set; }   // CastInterruptReason
}

/// <summary>
/// 一条战斗表现事件（批量包里的最小单元）。
/// <para>
/// 公开的 <see cref="ResDamage"/>/<see cref="ResHeal"/> 仍然保留（调试/旧抓包可解析），
/// 但场景**不再逐条广播**它们——改由 <see cref="ResCombatBatch"/> 按 tick 合并下发。
/// 原因是实测：一个伤害事件要发给 3×3 格内 ~80 个玩家，
/// 1200 人战斗时逐条广播会到 6 万条/秒量级。
/// </para>
/// </summary>
[ProtoContract]
public sealed class CombatEventWire
{
    /// <summary>见 <see cref="CombatEventKind"/>。</summary>
    [ProtoMember(1)] public byte Kind { get; set; }

    [ProtoMember(2)] public long AttackerWorldId { get; set; }
    [ProtoMember(3)] public long TargetWorldId { get; set; }
    [ProtoMember(4)] public int Amount { get; set; }
    [ProtoMember(5)] public bool Crit { get; set; }
    [ProtoMember(6)] public bool Miss { get; set; }
    [ProtoMember(7)] public int SkillId { get; set; }
    [ProtoMember(8)] public int TargetHp { get; set; }
    [ProtoMember(9)] public int TargetMaxHp { get; set; }

    /// <summary>读条事件的读条时长(ms) / 打断原因 / Buff 剩余(ms)，按 Kind 解释。</summary>
    [ProtoMember(10)] public int Param { get; set; }
}

/// <summary>战斗事件类型（批量包 Kind 字段）。</summary>
public static class CombatEventKind
{
    public const byte Damage = 1;
    public const byte Heal = 2;

    /// <summary>读条开始（Param = 读条时长 ms）。打断仍然走 <see cref="ResCastInterrupt"/>，因为施法者要立刻停条。</summary>
    public const byte CastStart = 3;
}

/// <summary>
/// 战斗表现批量包：同一 100ms 内、同一个观察者能看到的所有战斗事件合成一条。
/// <para>
/// 对比逐条广播：条数从 `事件 × 观察者` 降到 `有事件的观察者`，
/// 且同一场群战的多个伤害只占一个包的一小段。
/// </para>
/// </summary>
[ProtoContract]
public sealed class ResCombatBatch : IMessage
{
    [ProtoMember(1)] public CombatEventWire[] Events { get; set; }
}

[ProtoContract]
public sealed class ResDamage : IMessage
{
    [ProtoMember(1)] public long AttackerWorldId { get; set; }
    [ProtoMember(2)] public long TargetWorldId { get; set; }
    [ProtoMember(3)] public int Damage { get; set; }
    [ProtoMember(4)] public bool Crit { get; set; }
    [ProtoMember(5)] public bool Miss { get; set; }
    [ProtoMember(6)] public int TargetHp { get; set; }
    [ProtoMember(7)] public int TargetMaxHp { get; set; }
    [ProtoMember(8)] public int SkillId { get; set; }
}

[ProtoContract]
public sealed class ResHeal : IMessage
{
    [ProtoMember(1)] public long CasterWorldId { get; set; }
    [ProtoMember(2)] public long TargetWorldId { get; set; }
    [ProtoMember(3)] public int Amount { get; set; }
    [ProtoMember(4)] public int TargetHp { get; set; }
    [ProtoMember(5)] public int TargetMaxHp { get; set; }
}

[ProtoContract]
public sealed class ResAuraChange : IMessage
{
    [ProtoMember(1)] public long WorldId { get; set; }
    [ProtoMember(2)] public int AuraId { get; set; }
    [ProtoMember(3)] public int Stacks { get; set; }
    [ProtoMember(4)] public int RemainMs { get; set; }
    [ProtoMember(5)] public bool Removed { get; set; }
    [ProtoMember(6)] public long CasterWorldId { get; set; }
}

[ProtoContract]
public sealed class ResDeath : IMessage
{
    [ProtoMember(1)] public long WorldId { get; set; }
    [ProtoMember(2)] public long KillerWorldId { get; set; }
    [ProtoMember(3)] public byte Reason { get; set; }
}

[ProtoContract]
public sealed class ResRevive : IMessage
{
    [ProtoMember(1)] public long WorldId { get; set; }
    [ProtoMember(2)] public int Hp { get; set; }
    [ProtoMember(3)] public int Mp { get; set; }
}

// ============================ Scene · 战斗相关 ============================

/// <summary>普攻：无读条，走普通攻击间隔。</summary>
[ProtoContract]
public sealed class ReqAttack : IMessage
{
    [ProtoMember(1)] public long TargetWorldId { get; set; }
}

[ProtoContract]
public sealed class ReqPickup : IMessage
{
    [ProtoMember(1)] public long DropWorldId { get; set; }
}

[ProtoContract]
public sealed class ResPickup : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public int Tid { get; set; }
    [ProtoMember(3)] public int Num { get; set; }
    [ProtoMember(4)] public long InstanceId { get; set; }
}

/// <summary>怪物状态同步（5Hz）。</summary>
[ProtoContract]
public sealed class ResMonsterState : IMessage
{
    [ProtoMember(1)] public long WorldId { get; set; }
    [ProtoMember(2)] public int Hp { get; set; }
    [ProtoMember(3)] public int MaxHp { get; set; }
    [ProtoMember(4)] public byte AiState { get; set; }
    [ProtoMember(5)] public float X { get; set; }
    [ProtoMember(6)] public float Z { get; set; }
    [ProtoMember(7)] public long TargetWorldId { get; set; }
}

/// <summary>掉落物出现。</summary>
[ProtoContract]
public sealed class ResDropSpawn : IMessage
{
    [ProtoMember(1)] public long WorldId { get; set; }
    [ProtoMember(2)] public int Tid { get; set; }
    [ProtoMember(3)] public int Num { get; set; }
    [ProtoMember(4)] public float X { get; set; }
    [ProtoMember(5)] public float Z { get; set; }
    [ProtoMember(6)] public long OwnerPlayerId { get; set; }  // 0 = 无归属
}

/// <summary>经验获得。</summary>
[ProtoContract]
public sealed class ResExpGain : IMessage
{
    [ProtoMember(1)] public long Exp { get; set; }
    [ProtoMember(2)] public int Level { get; set; }
    [ProtoMember(3)] public long ExpNow { get; set; }
    [ProtoMember(4)] public long ExpNext { get; set; }
    [ProtoMember(5)] public bool LevelUp { get; set; }
}
