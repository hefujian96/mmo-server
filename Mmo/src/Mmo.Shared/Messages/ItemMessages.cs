using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Messages;

// ============================ Item（M3） ============================

/// <summary>背包里的一格。</summary>
[ProtoContract]
public sealed class ItemSlot
{
    [ProtoMember(1)] public long InstanceId { get; set; }
    [ProtoMember(2)] public int Tid { get; set; }
    [ProtoMember(3)] public int Num { get; set; }
    [ProtoMember(4)] public int Strengthen { get; set; }
    [ProtoMember(5)] public bool Bound { get; set; }
    [ProtoMember(6)] public byte EquipSlot { get; set; }   // 0 = 在背包
}

[ProtoContract]
public sealed class ReqPullBackpack : IMessage
{
}

[ProtoContract]
public sealed class ResBackpack : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long Coin { get; set; }
    [ProtoMember(3)] public ItemSlot[] Items { get; set; }
    [ProtoMember(4)] public int Capacity { get; set; }
}

[ProtoContract]
public sealed class ReqEquip : IMessage
{
    [ProtoMember(1)] public long InstanceId { get; set; }
}

[ProtoContract]
public sealed class ResEquip : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long InstanceId { get; set; }
    [ProtoMember(3)] public byte Slot { get; set; }
    [ProtoMember(4)] public int Attack { get; set; }
    [ProtoMember(5)] public int Defense { get; set; }
    [ProtoMember(6)] public int MaxHp { get; set; }
}

[ProtoContract]
public sealed class ReqUnequip : IMessage
{
    [ProtoMember(1)] public byte Slot { get; set; }
}

[ProtoContract]
public sealed class ResUnequip : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public byte Slot { get; set; }
}

[ProtoContract]
public sealed class ReqDestroyItem : IMessage
{
    [ProtoMember(1)] public long InstanceId { get; set; }
    [ProtoMember(2)] public int Num { get; set; }
}

[ProtoContract]
public sealed class ResDestroyItem : IMessage
{
    [ProtoMember(1)] public int Code { get; set; }
    [ProtoMember(2)] public long InstanceId { get; set; }
    [ProtoMember(3)] public int Remain { get; set; }
}

/// <summary>增量推送：物品变化。</summary>
[ProtoContract]
public sealed class ResItemChanged : IMessage
{
    [ProtoMember(1)] public ItemSlot Slot { get; set; }
    [ProtoMember(2)] public bool Removed { get; set; }
    [ProtoMember(3)] public long Coin { get; set; }
}
