using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

// ============================ Fight（M2） ============================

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
