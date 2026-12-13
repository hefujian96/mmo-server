using System.Collections.Generic;

namespace Mmo.Server.Core.Base;

/// <summary>账号记录。</summary>
public sealed class AccountRecord
{
    public long AccountId { get; set; }
    public string Name { get; set; }
    public long CreatedAt { get; set; }
}

/// <summary>角色身上的物品记录。</summary>
public sealed class ItemRecord
{
    public long Id { get; set; }
    public int Tid { get; set; }
    public int Num { get; set; } = 1;
    public int Strengthen { get; set; }
    public bool Bound { get; set; }
}

/// <summary>角色记录。</summary>
public sealed class PlayerRecord
{
    public long PlayerId { get; set; }
    public long AccountId { get; set; }
    public string Name { get; set; }
    public int Job { get; set; }
    public int Level { get; set; } = 1;
    public long Exp { get; set; }
    public int Hp { get; set; } = 100;
    public int MaxHp { get; set; } = 100;
    public int Mp { get; set; } = 50;
    public int MaxMp { get; set; } = 50;
    public long Ucoin { get; set; }
    public int MapId { get; set; } = 1;
    public float X { get; set; }
    public float Z { get; set; }
    public long EquippedWeapon { get; set; }
    public List<ItemRecord> Items { get; set; } = new();
    public long UpdatedAt { get; set; }
}
