using System;
using System.Collections.Generic;
using Mmo.Game.Items;
using Mmo.Shared.Protocol;
using Mmo.Shared.Messages;
using ProtoBuf;

namespace Mmo.Server.Data;

/// <summary>写库的抽象。本地直写 or 远程 RPC——上层不关心。</summary>
public interface IDataWriter
{
    /// <summary>把一批变更写进去。返回成功条数；抛异常表示失败。</summary>
    int Write(IReadOnlyList<DataChange> batch);
}

// =====================================================================
//  RPC 线格式（Data 进程独立后，批次要跨进程传输）
// =====================================================================

[ProtoContract]
public sealed class PlayerWire
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public long AccountId { get; set; }
    [ProtoMember(3)] public string Name { get; set; } = "";
    [ProtoMember(4)] public int Job { get; set; }
    [ProtoMember(5)] public int Level { get; set; }
    [ProtoMember(6)] public long Exp { get; set; }
    [ProtoMember(7)] public int Hp { get; set; }
    [ProtoMember(8)] public int MaxHp { get; set; }
    [ProtoMember(9)] public int Mp { get; set; }
    [ProtoMember(10)] public int MaxMp { get; set; }
    [ProtoMember(11)] public long Coin { get; set; }
    [ProtoMember(12)] public int MapId { get; set; }
    [ProtoMember(13)] public float X { get; set; }
    [ProtoMember(14)] public float Z { get; set; }
}

[ProtoContract]
public sealed class ItemWire
{
    [ProtoMember(1)] public long Id { get; set; }
    [ProtoMember(2)] public int Tid { get; set; }
    [ProtoMember(3)] public int Num { get; set; }
    [ProtoMember(4)] public int Strengthen { get; set; }
    [ProtoMember(5)] public bool Bound { get; set; }
    [ProtoMember(6)] public byte[] Affixes { get; set; }
}

[ProtoContract]
public sealed class LogWire
{
    [ProtoMember(1)] public string TraceId { get; set; } = "";
    [ProtoMember(2)] public long PlayerId { get; set; }
    [ProtoMember(3)] public byte Op { get; set; }
    [ProtoMember(4)] public long InstanceId { get; set; }
    [ProtoMember(5)] public int Tid { get; set; }
    [ProtoMember(6)] public int DeltaNum { get; set; }
    [ProtoMember(7)] public long DeltaCoin { get; set; }
    [ProtoMember(8)] public string Reason { get; set; } = "";
    [ProtoMember(9)] public long CreatedAt { get; set; }
}

[ProtoContract]
public sealed class DataChangeWire
{
    [ProtoMember(1)] public byte Kind { get; set; }
    [ProtoMember(2)] public long Key { get; set; }
    [ProtoMember(3)] public long OwnerId { get; set; }
    [ProtoMember(4)] public PlayerWire Player { get; set; }
    [ProtoMember(5)] public ItemWire Item { get; set; }
    [ProtoMember(6)] public LogWire Log { get; set; }

    // 轻量变更（位置/经验/装备）只带必要字段
    [ProtoMember(7)] public int MapId { get; set; }
    [ProtoMember(8)] public float X { get; set; }
    [ProtoMember(9)] public float Z { get; set; }
    [ProtoMember(10)] public int Level { get; set; }
    [ProtoMember(11)] public long Exp { get; set; }
    [ProtoMember(12)] public byte[] EquipSlots { get; set; }
    [ProtoMember(13)] public long[] EquipInstanceIds { get; set; }
    [ProtoMember(14)] public RpcTradeSettlement Settlement { get; set; }
    [ProtoMember(15)] public long? ExpectedCoin { get; set; }

    /// <summary>进度/位置的单调版本（旧版本写入会被 SQL 丢弃）。</summary>
    [ProtoMember(16)] public long Version { get; set; }
}

[ProtoContract]
public sealed class DataBatchWire : IMessage
{
    [ProtoMember(1)] public DataChangeWire[] Changes { get; set; }
}

/// <summary>领域对象 ↔ 线格式。</summary>
public static class DataWireConvert
{
    public static DataChangeWire ToWire(DataChange c)
    {
        var w = new DataChangeWire
        {
            Kind = (byte)c.Kind,
            Key = c.Key,
            OwnerId = c.OwnerId,
            Version = c.Version,
        };

        switch (c.Kind)
        {
            case DataChangeKind.TradeSettlement:
                w.Settlement = Serializer.DeepClone(c.Settlement);
                break;

            case DataChangeKind.UpsertPlayer:
            {
                var p = c.Player;
                w.ExpectedCoin = c.ExpectedCoin;
                w.Player = new PlayerWire
                {
                    PlayerId = p.PlayerId,
                    AccountId = p.AccountId,
                    Name = p.Name,
                    Job = p.Job,
                    Level = p.Level,
                    Exp = p.Exp,
                    Hp = p.Hp,
                    MaxHp = p.MaxHp,
                    Mp = p.Mp,
                    MaxMp = p.MaxMp,
                    Coin = p.Coin,
                    MapId = p.MapId,
                    X = p.X,
                    Z = p.Z,
                };
                break;
            }

            case DataChangeKind.UpsertItem:
            {
                var it = c.Item;
                w.Item = new ItemWire
                {
                    Id = it.Id,
                    Tid = it.Tid,
                    Num = it.Num,
                    Strengthen = it.Strengthen,
                    Bound = it.Bound,
                    Affixes = it.Affixes,
                };
                break;
            }

            case DataChangeKind.AppendLog:
            {
                var l = c.Log;
                w.Log = new LogWire
                {
                    TraceId = l.TraceId ?? "",
                    PlayerId = l.PlayerId,
                    Op = (byte)l.Op,
                    InstanceId = l.InstanceId,
                    Tid = l.Tid,
                    DeltaNum = l.DeltaNum,
                    DeltaCoin = l.DeltaCoin,
                    Reason = l.Reason ?? "",
                    CreatedAt = l.CreatedAt,
                };
                break;
            }

            case DataChangeKind.UpdatePosition:
                w.MapId = c.MapId;
                w.X = c.X;
                w.Z = c.Z;
                break;

            case DataChangeKind.UpdateProgress:
                w.Level = c.Level;
                w.Exp = c.Exp;
                break;

            case DataChangeKind.UpsertEquip:
            {
                int n = c.EquipSlots?.Length ?? 0;
                var slots = new byte[n];
                for (int i = 0; i < n; i++) slots[i] = (byte)c.EquipSlots[i];
                w.EquipSlots = slots;
                w.EquipInstanceIds = c.EquipInstanceIds ?? Array.Empty<long>();
                break;
            }
        }

        return w;
    }

    /// <summary>线格式 → 领域对象。写库只需要字段，不需要完整的 PlayerData。</summary>
    public static DataChange FromWire(DataChangeWire w)
    {
        var kind = (DataChangeKind)w.Kind;

        switch (kind)
        {
            case DataChangeKind.TradeSettlement:
                return new DataChange { Kind = kind, Key = w.Key, Settlement = w.Settlement };

            case DataChangeKind.UpsertPlayer:
            {
                var pw = w.Player;
                var p = new PlayerData
                {
                    PlayerId = pw.PlayerId,
                    AccountId = pw.AccountId,
                    Name = pw.Name,
                    Job = pw.Job,
                    Level = pw.Level,
                    Exp = pw.Exp,
                    Hp = pw.Hp,
                    MaxHp = pw.MaxHp,
                    Mp = pw.Mp,
                    MaxMp = pw.MaxMp,
                    Coin = pw.Coin,
                    MapId = pw.MapId,
                    X = pw.X,
                    Z = pw.Z,
                };
                return new DataChange { Kind = kind, Key = w.Key, Player = p, ExpectedCoin = w.ExpectedCoin };
            }

            case DataChangeKind.UpsertItem:
            {
                var iw = w.Item;
                var it = new ItemInstance
                {
                    Id = iw.Id,
                    Tid = iw.Tid,
                    Num = iw.Num,
                    Strengthen = iw.Strengthen,
                    Bound = iw.Bound,
                    Affixes = iw.Affixes,
                };
                return new DataChange { Kind = kind, Key = w.Key, OwnerId = w.OwnerId, Item = it };
            }

            case DataChangeKind.DeleteItem:
                return new DataChange { Kind = kind, Key = w.Key };

            case DataChangeKind.AppendLog:
            {
                var lw = w.Log;
                return new DataChange
                {
                    Kind = kind,
                    Key = w.Key,
                    Log = new AssetLogEntry
                    {
                        TraceId = lw.TraceId,
                        PlayerId = lw.PlayerId,
                        Op = (AssetOp)lw.Op,
                        InstanceId = lw.InstanceId,
                        Tid = lw.Tid,
                        DeltaNum = lw.DeltaNum,
                        DeltaCoin = lw.DeltaCoin,
                        Reason = lw.Reason,
                        CreatedAt = lw.CreatedAt,
                    },
                };
            }

            case DataChangeKind.UpdatePosition:
                return new DataChange
                {
                    Kind = kind,
                    Key = w.Key,
                    MapId = w.MapId,
                    X = w.X,
                    Z = w.Z,
                    Version = w.Version,
                };

            case DataChangeKind.UpdateProgress:
                return new DataChange
                {
                    Kind = kind,
                    Key = w.Key,
                    Level = w.Level,
                    Exp = w.Exp,
                    Version = w.Version,
                };

            case DataChangeKind.UpsertEquip:
            {
                int n = w.EquipSlots?.Length ?? 0;
                var slots = new EquipSlot[n];
                for (int i = 0; i < n; i++) slots[i] = (EquipSlot)w.EquipSlots[i];

                return new DataChange
                {
                    Kind = kind,
                    Key = w.Key,
                    EquipSlots = slots,
                    EquipInstanceIds = w.EquipInstanceIds ?? Array.Empty<long>(),
                };
            }
        }

        return null;
    }
}
