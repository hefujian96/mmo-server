using System;
using System.Collections.Generic;
using Mmo.Core.Diagnostics;
using Mmo.Game.Combat;
using Mmo.Game.Items;
using Mmo.Server.Data;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Core.Base;

/// <summary>仅对候选背包执行规则，收集本次要写入的行。外层负责提交和发布。</summary>
internal sealed class AssetDraft
{
    private readonly ItemConfig _items;
    private readonly PlayerData Player;
    public DataChange[] Changes { get; private set; } = Array.Empty<DataChange>();
    public long InstanceId { get; private set; }

    public AssetDraft(PlayerData player, ItemConfig items)
    {
        Player = player;
        _items = items;
    }

    private int Stage(params DataChange[] changes)
    {
        Changes = changes;
        return ErrorCode.Ok;
    }

    public int AddItem(long playerId, int tid, int num, string reason, string traceId)
        => tid <= 0 || num <= 0 ? ErrorCode.InvalidParam : ApplyReward(playerId, 0, tid, num, reason, traceId);

    public int AddCoin(long playerId, long delta, string reason, string traceId)
        => ApplyReward(playerId, delta, 0, 0, reason, traceId);

    /// <summary>金币、实际变动的物品栈和流水通过一次 DataWriteBatch 同时落库。</summary>
    public int Settle(long playerId, RpcTradeSettlement op, string traceId)
    {
        if (op == null || !op.ValidFor(playerId)) return ErrorCode.InvalidParam;
        return ApplyReward(playerId, op.Coin, op.Tid, op.Num, 0, op.Reason, traceId, op);
    }

    public int ApplyReward(long playerId, long coin, int tid, int num, string reason, string traceId)
        => ApplyReward(playerId, coin, tid, num, 0, reason, traceId, null);

    /// <summary>金币 + 物品 + 经验同一次提交（副本结算用：不允许金币成功、经验失败）。</summary>
    public int ApplyReward(long playerId, long coin, int tid, int num, long exp, string reason, string traceId)
        => ApplyReward(playerId, coin, tid, num, exp, reason, traceId, null);

    private int ApplyReward(long playerId, long coin, int tid, int num, long exp, string reason, string traceId,
                            RpcTradeSettlement settlement)
    {
        if (exp < 0 || exp > long.MaxValue - Player.Exp || tid < 0 || num < 0 || (tid == 0) != (num == 0)) return ErrorCode.InvalidParam;
        var p = Player;
        if (coin < -p.Coin || coin > long.MaxValue - p.Coin) return ErrorCode.NotEnoughCoin;

        var changes = new List<DataChange>(5);
        if (settlement != null)
            changes.Add(new DataChange { Kind = DataChangeKind.TradeSettlement, Key = playerId, Settlement = settlement });
        if (tid > 0)
        {
            var changed = new List<ItemInstance>();
            if (!p.AddItem(tid, num, _items, out var added, changed)) return ErrorCode.BagFull;
            InstanceId = added.Id;
            foreach (var item in changed) changes.Add(DataChange.ForItem(playerId, item));
            changes.Add(DataChange.ForLog(
                AssetLogEntry.Item(traceId, playerId, AssetOp.Gain, added.Id, tid, num, reason)));
        }
        if (coin != 0)
        {
            p.AddCoin(coin);
            changes.Add(DataChange.ForPlayer(p, p.Coin - coin));
            changes.Add(DataChange.ForLog(AssetLogEntry.Coin(traceId, playerId, coin, reason)));
        }
        if (exp > 0)
        {
            p.Exp += exp;
            while (p.Exp >= DamagePipeline.ExpToNext(p.Level))
            {
                p.Exp -= DamagePipeline.ExpToNext(p.Level);
                p.Level++;
            }
            changes.Add(DataChange.ForProgress(playerId, p.Level, p.Exp));
        }
        return changes.Count == 0 ? ErrorCode.Ok : Stage(changes.ToArray());
    }

    public int Destroy(long playerId, long instanceId, int num, string traceId, string reason = "destroy")
    {
        var p = Player;
        var item = p.Bag.Get(instanceId);
        if (item == null) return ErrorCode.ItemNotFound;

        int take = num <= 0 ? item.Num : Math.Min(num, item.Num);
        int tid = item.Tid;

        if (!p.ConsumeItem(instanceId, take)) return ErrorCode.NotEnoughItem;

        var remaining = p.Bag.Get(instanceId);
        return Stage(
            remaining == null ? DataChange.ForItemDelete(instanceId) : DataChange.ForItem(playerId, remaining),
            DataChange.ForLog(AssetLogEntry.Item(traceId, playerId, AssetOp.Destroy, instanceId, tid, -take, reason)));
    }

    /// <summary>
    /// 托管：把物品从背包原子扣走，返回它的 tid/num。
    /// <para>拍卖上架用它——**扣物品这件事只在 Base 里做**，Trade 不碰资产。</para>
    /// </summary>
    public int Escrow(long playerId, long instanceId, out int tid, out int num)
    {
        tid = 0;
        num = 0;

        var p = Player;
        var item = p.Bag.Get(instanceId);
        if (item == null) return ErrorCode.ItemNotFound;

        tid = item.Tid;
        num = item.Num;
        return Destroy(playerId, instanceId, num, Trace.Next());
    }

    // ================================================================
    //  装备
    // ================================================================

    public int Equip(long playerId, long instanceId, string traceId)
    {
        var p = Player;
        var before = p.Bag.Get(instanceId);
        if (before == null) return ErrorCode.ItemNotFound;
        int tid = before.Tid;

        if (!p.TryEquip(instanceId, _items, out int err)) return err;

        p.ApplyEquipStats(_items);
        return Stage(DataChange.ForEquip(playerId, p.Equip), DataChange.ForPlayer(p, p.Coin),
            DataChange.ForItem(playerId, before),
            DataChange.ForLog(AssetLogEntry.Item(traceId, playerId, AssetOp.Equip, instanceId, tid, 0, "equip")));
    }

    public int Unequip(long playerId, byte slot, string traceId)
    {
        var p = Player;
        if (!p.Equip.TryGetValue((EquipSlot)slot, out var item)) return ErrorCode.ItemNotFound;
        int tid = item.Tid;

        if (!p.TryUnequip((EquipSlot)slot, out int err)) return err;

        p.ApplyEquipStats(_items);
        return Stage(DataChange.ForEquip(playerId, p.Equip), DataChange.ForPlayer(p, p.Coin),
            DataChange.ForItem(playerId, item),
            DataChange.ForLog(AssetLogEntry.Item(traceId, playerId, AssetOp.Unequip, item.Id, tid, 0, "unequip")));
    }

    /// <summary>强化等级上限（P0 固定 10）。</summary>
    public const int MaxStrengthen = 10;

    /// <summary>
    /// 装备强化：消耗金币提升强化等级。
    /// <para>P0 规则：cost = 100 × (当前强化 + 1)，上限 +10；强化只影响已装备的属性。</para>
    /// </summary>
    public int Strengthen(long playerId, long instanceId, out int newLevel, out long cost)
    {
        newLevel = 0;
        cost = 0;

        var p = Player;
        var item = p.Bag.Get(instanceId);
        bool equipped = false;

        if (item == null)
        {
            foreach (var kv in p.Equip)
            {
                if (kv.Value.Id != instanceId) continue;
                item = kv.Value;
                equipped = true;
                break;
            }
        }
        else
        {
            foreach (var kv in p.Equip)
            {
                if (kv.Value.Id != instanceId) continue;
                equipped = true;
                break;
            }
        }

        if (item == null) return ErrorCode.ItemNotFound;

        newLevel = item.Strengthen;
        if (item.Strengthen >= MaxStrengthen) return ErrorCode.InvalidParam;

        cost = 100L * (item.Strengthen + 1);
        if (!p.AddCoin(-cost)) return ErrorCode.NotEnoughCoin;

        item.Strengthen++;
        newLevel = item.Strengthen;

        if (equipped) p.ApplyEquipStats(_items);
        string trace = Trace.Next();
        return Stage(DataChange.ForItem(playerId, item), DataChange.ForPlayer(p, p.Coin + cost),
            DataChange.ForLog(AssetLogEntry.Coin(trace, playerId, -cost, "strengthen")),
            DataChange.ForLog(AssetLogEntry.Item(trace, playerId, AssetOp.Equip, instanceId, item.Tid, 0, "strengthen")));
    }

    public (int Code, IMessage Reply) Execute(RpcEnvelope env)
    {
        long pid = Player.PlayerId;
        string trace = RpcCodec.TraceOf(env.OpId);
        int code;
        switch ((RpcMethod)env.Method)
        {
            case RpcMethod.AddItem:
            case RpcMethod.PickupGrant:
            {
                var req = RpcCodec.Deserialize<RpcAddItemReq>(env.Payload);
                code = AddItem(pid, req.Tid, req.Num, string.IsNullOrEmpty(req.Reason) ? "rpc_add" : req.Reason, trace);
                return (code, new RpcAck { Code = code, InstanceId = InstanceId });
            }
            case RpcMethod.AddCoin:
            {
                var req = RpcCodec.Deserialize<RpcAddCoinReq>(env.Payload);
                code = AddCoin(pid, req.Delta, string.IsNullOrEmpty(req.Reason) ? "rpc_coin" : req.Reason, trace);
                return (code, new RpcAck { Code = code });
            }
            case RpcMethod.TradeSettlement:
            {
                var req = RpcCodec.Deserialize<RpcTradeSettlement>(env.Payload);
                code = Settle(pid, req, trace);
                return (code, new RpcAck { Code = code, Message = req.Reason });
            }
            case RpcMethod.CommitBid:
            {
                var bid = RpcCodec.Deserialize<BidSettlement>(env.Payload);
                code = bid.Price > 0 && bid.AuctionId > 0
                    ? AddCoin(pid, -bid.Price, "auction_bid", trace) : ErrorCode.InvalidParam;
                return (code, new RpcAck { Code = code, Message = "auction_bid" });
            }
            case RpcMethod.RedeemTicket:
            {
                var ticket = RpcCodec.Deserialize<RpcRedeemTicket>(env.Payload);
                if (ticket.Kind <= 0 || ticket.ItemId <= 0 || ticket.TicketTid <= 0)
                    return (ErrorCode.InvalidParam, new RpcAck { Code = ErrorCode.InvalidParam });
                long instance = 0;
                foreach (var item in Player.Bag.All)
                    if (item.Tid == ticket.TicketTid && item.Num > 0) { instance = item.Id; break; }
                code = instance == 0 ? ErrorCode.NotEnoughItem : Destroy(pid, instance, 1, trace, "life_unlock");
                return (code, new RpcAck { Code = code, InstanceId = instance });
            }
            case RpcMethod.ShopPurchase:
            {
                var quote = RpcCodec.Deserialize<RpcShopPurchase>(env.Payload);
                if (quote.Quantity is < 1 or > 99 || quote.Price < 0 || quote.Tid <= 0 ||
                    quote.Units <= 0 || quote.Units > int.MaxValue / quote.Quantity || quote.DailyLimit < 0)
                    return (ErrorCode.InvalidParam, new ResShopBuy { Code = ErrorCode.InvalidParam });
                long cost = (long)quote.Quantity * quote.Price;
                int count = quote.Units * quote.Quantity;
                code = ApplyReward(pid, -cost, quote.Tid, count, "shop_buy", trace);
                return (code, new ResShopBuy
                {
                    Code = code, Tid = quote.Tid, Num = code == 0 ? count : 0, Cost = cost, Coin = Player.Coin,
                    Message = code switch { ErrorCode.BagFull => "背包已满", ErrorCode.NotEnoughCoin => "金币不足", _ => "" }
                });
            }
            case RpcMethod.GainExp:
            {
                var req = RpcCodec.Deserialize<RpcGainExpReq>(env.Payload);
                int oldLevel = Player.Level;
                code = req.Exp > 0 ? ApplyReward(pid, 0, 0, 0, req.Exp, "monster", trace) : ErrorCode.InvalidParam;
                return (code, new RpcProgressResult { Code = code, Level = Player.Level, Exp = Player.Exp,
                    LevelUp = Player.Level > oldLevel });
            }
            case RpcMethod.GrantReward:
            {
                var req = RpcCodec.Deserialize<RpcGrantRewardReq>(env.Payload);
                code = ApplyReward(pid, req.Coin, req.Tid, req.Num, req.Exp, string.IsNullOrEmpty(req.Reason) ? "grant" : req.Reason, trace);
                return (code, new RpcAck { Code = code, InstanceId = InstanceId });
            }
            case RpcMethod.Equip:
            {
                var req = RpcCodec.Deserialize<ReqEquip>(env.Payload);
                code = Equip(pid, req.InstanceId, trace);
                return (code, new ResEquip { Code = code, InstanceId = req.InstanceId, Attack = Player.EquipAttack,
                    Defense = Player.EquipDefense, MaxHp = Player.MaxHp });
            }
            case RpcMethod.Unequip:
            {
                var req = RpcCodec.Deserialize<ReqUnequip>(env.Payload);
                code = Unequip(pid, req.Slot, trace);
                return (code, new ResUnequip { Code = code, Slot = req.Slot });
            }
            case RpcMethod.DestroyItem:
            {
                var req = RpcCodec.Deserialize<ReqDestroyItem>(env.Payload);
                code = Destroy(pid, req.InstanceId, req.Num, trace);
                return (code, new ResDestroyItem { Code = code, InstanceId = req.InstanceId });
            }
            case RpcMethod.EscrowItem:
            {
                var req = RpcCodec.Deserialize<RpcEscrowReq>(env.Payload);
                code = Escrow(pid, req.InstanceId, out int tid, out int num);
                return (code, new RpcEscrowResp { Code = code, Tid = tid, Num = num });
            }
            case RpcMethod.EquipStrengthen:
            {
                var req = RpcCodec.Deserialize<ReqEquipStrengthen>(env.Payload);
                code = Strengthen(pid, req.InstanceId, out int level, out long cost);
                return (code, new ResEquipStrengthen { Code = code, InstanceId = req.InstanceId, Strengthen = level,
                    Cost = cost, Coin = Player.Coin, Message = code == ErrorCode.Ok ? "" : "强化失败" });
            }
            default: throw new ArgumentOutOfRangeException(nameof(env.Method));
        }
    }
}
