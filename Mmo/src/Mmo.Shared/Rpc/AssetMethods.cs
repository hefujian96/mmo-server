using System;
using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Rpc;

public static class AssetMethods
{
    public static readonly System.Collections.Generic.IReadOnlyList<RpcMethod> Mutations = Array.AsReadOnly(new[]
    {
        RpcMethod.Equip, RpcMethod.Unequip, RpcMethod.DestroyItem, RpcMethod.EscrowItem,
        RpcMethod.EquipStrengthen, RpcMethod.TradeSettlement, RpcMethod.AddCoin,
        RpcMethod.AddItem, RpcMethod.GrantReward, RpcMethod.PickupGrant, RpcMethod.GainExp, RpcMethod.ShopPurchase, RpcMethod.CommitBid, RpcMethod.RedeemTicket
    });

    public static bool IsMutation(RpcMethod method) => System.Linq.Enumerable.Contains(Mutations, method);

    public static bool ValidId(string id)
    {
        if (id == null || id.Length is < 1 or > 64) return false;
        foreach (char ch in id)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or ':')) return false;
        return true;
    }
}

[ProtoContract]
public sealed class AssetReceipt : IMessage
{
    [ProtoMember(1)] public long PlayerId { get; set; }
    [ProtoMember(2)] public string CommandId { get; set; } = "";
    [ProtoMember(3)] public int Method { get; set; }
    [ProtoMember(4)] public byte[] RequestHash { get; set; } = Array.Empty<byte>();
    [ProtoMember(5)] public int Code { get; set; }
    [ProtoMember(6)] public byte[] Result { get; set; } = Array.Empty<byte>();
    [ProtoMember(7)] public long Version { get; set; }
    [ProtoMember(8)] public bool Replay { get; set; }
}
