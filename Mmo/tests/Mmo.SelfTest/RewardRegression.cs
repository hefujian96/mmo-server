using System;
using System.Linq;
using System.Threading.Tasks;
using Mmo.Game.Items;
using Mmo.Server.BattleHost;
using Mmo.Server.Core.Base;
using Mmo.Server.Data;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.SelfTest;

internal static partial class Program
{
    private static async Task TestRewardOrders(string cs, long pid, MySqlConnection conn, Func<string, long> read)
    {
        using var writer = new MySqlDataWriter(cs);
        using var data = new DataService(cs, writer);
        var repo = new PlayerDataRepository(cs, ItemConfig.Empty);
        using var assets = new AssetService(repo, data, ItemConfig.Empty);
        writer.Write(new[] { DataChange.ForPlayer(new PlayerData { PlayerId = pid, AccountId = pid, Name = "r" + pid }) });
        var store = new RewardOrders(cs);
        Task<RpcEnvelope> Send(RewardOrder order) => assets.ExecuteAsync(new RpcEnvelope
        {
            CommandId = order.CommandId, Method = (int)RpcMethod.GrantReward,
            OpId = RpcCodec.MakeOpId(pid, 0, Trace.Next()), Payload = RpcCodec.Serialize(order.Request)
        });
        void Sql(string text)
        {
            using var command = conn.CreateCommand();
            command.CommandText = text;
            command.ExecuteNonQuery();
        }

        var profileCache = new BaseService(new MySqlPlayerStore(cs), data);
        await profileCache.GetProfileAsync(pid);
        await assets.GetAsync(pid);
        long now = Environment.TickCount64;
        Check("活跃资产不会被过早回收", !assets.EvictIfIdle(pid, now) && assets.CachedCount == 1);
        Check("过期档案与闲置背包可回收并重载", profileCache.SweepProfiles(now + 31_000) == 1 &&
            assets.IdlePlayers(now + 301_000).Contains(pid) && assets.EvictIfIdle(pid, now + 301_000) &&
            assets.CachedCount == 0 && (await assets.GetAsync(pid)).PlayerId == pid);
        var sign = new RpcGrantRewardReq { Coin = 50, Tid = 5009, Num = 1, Reason = "sign_in" };
        const string day = "sign:2026-12-13";
        var same = await Task.WhenAll(store.ReserveAsync(pid, day, sign), new RewardOrders(cs).ReserveAsync(pid, day, sign));
        Check("两实例并发签到只有一张奖励单", same[0].CommandId == same[1].CommandId && same.Count(o => o.Recovered) == 1);
        string id = same[0].CommandId;
        Sql($"UPDATE reward_order SET retryAt=0 WHERE commandId='{id}'");
        var recovered = (await new RewardOrders(cs).ClaimDueAsync()).Single(x => x.CommandId == id);
        Check("重启领取超时任务且有退避", recovered.Recovered &&
            !(await store.ClaimDueAsync()).Any(o => o.CommandId == id));
        await Send(recovered);
        var replay = await Send(same[1]);
        Check("签到成功丢回包后重放不重复发奖", replay.Code == 0 && repo.Load(pid).Coin == 50 &&
            repo.Load(pid).Bag.CountOf(5009) == 1 && await store.ReserveAsync(pid, day, sign) == null &&
            read($"SELECT status FROM reward_order WHERE commandId='{id}'") == 1);

        var reject = await store.ReserveAsync(pid, "sign:2026-12-14", sign);
        assets.Get(pid).Bag.Capacity = 1;
        var denied = await Send(reject);
        Check("满包不会消费签到资格", denied.Code == 0 && RpcCodec.Deserialize<RpcAck>(denied.Payload).Code == ErrorCode.BagFull &&
            read($"SELECT COUNT(*) FROM player_daily WHERE pid={pid}") == 1);
        assets.Unload(pid);
        var retry = await store.ReserveAsync(pid, "sign:2026-12-14", sign);
        Check("明确拒绝后新申请使用不同命令", retry.CommandId != reject.CommandId && (await Send(retry)).Code == 0 &&
            repo.Load(pid).Coin == 100);

        Sql($"INSERT INTO dungeon_daily(pid,dungeonId,day,used,settled) VALUES({pid},1,'2026-12-13',1,0)");
        var dungeon = await store.ReserveAsync(pid, "2026-12-13", new RpcGrantRewardReq { Coin = 10, Exp = 15 }, 1);
        var restored = await new RewardOrders(cs).ReserveAsync(pid, "2026-12-13", new RpcGrantRewardReq { Coin = 99 }, 1);
        Check("配置变化后原副本单继续使用原奖励", restored.CommandId == dungeon.CommandId && restored.Request.Coin == 10);
        var tampered = dungeon with { Request = new RpcGrantRewardReq { Coin = 555 } };
        Check("奖励快照不匹配时全部回滚", (await Send(tampered)).Code != 0 &&
            await repo.FindCommandAsync(pid, dungeon.CommandId) == null && repo.Load(pid).Coin == 100);
        await Send(restored);
        await Send(dungeon);
        Check("副本次数、金币、经验同一事务且只结算一次", repo.Load(pid).Coin == 110 && repo.Load(pid).Exp == 15 &&
            read($"SELECT settled FROM dungeon_daily WHERE pid={pid}") == 1 &&
            await store.ReserveAsync(pid, "2026-12-13", dungeon.Request, 1) == null);
        string pick = "rw-pick-" + Guid.NewGuid().ToString("N");
        var item = new RpcGrantRewardReq { Tid = 5008, Num = 1, Reason = "monster_drop" };
        Check("高价值拾取重复预留只接受原始权益", await store.ReservePickupAsync(pid, pick, item)
            && await store.ReservePickupAsync(pid, pick, item) && !await store.ReservePickupAsync(pid, pick,
                new RpcGrantRewardReq { Tid = 5004, Num = 1, Reason = "monster_drop" }));
        Sql($"UPDATE reward_order SET retryAt=0 WHERE commandId='{pick}'");
        var drop = (await new RewardOrders(cs).ClaimDueAsync()).Single(o => o.CommandId == pick);
        var savedDrop = await Send(drop);
        await Send(drop);
        Check("场景消失后恢复入包且原单重放不复制", savedDrop.Code == 0 && repo.Load(pid).Bag.CountOf(5008) == 1
            && RpcCodec.Deserialize<RpcAck>(savedDrop.Payload).InstanceId > 0);

        var quote = new RpcShopPurchase { Tid = 5004, Quantity = 1, Units = 2, Price = 10, DailyLimit = 1 };
        async Task<ResShopBuy> Buy(AssetService service, string key)
        {
            var env = new RpcEnvelope { Method = (int)RpcMethod.ShopPurchase, CommandId = key,
                OpId = RpcCodec.MakeOpId(pid, 0, Trace.Next()), Payload = RpcCodec.Serialize(quote) };
            var result = await service.ExecuteAsync(env);
            if (result.Code == 503) result = await service.ExecuteAsync(env); // 原单重试过期版本
            if (result.Code != 0) throw new InvalidOperationException($"Shop test RPC {result.Code}");
            return RpcCodec.Deserialize<ResShopBuy>(result.Payload);
        }
        using var other = new AssetService(repo, data, ItemConfig.Empty);
        other.Get(pid);
        var buys = await Task.WhenAll(Buy(assets, "shop-a"), Buy(other, "shop-b"));
        int winner = Array.FindIndex(buys, b => b.Code == 0);
        Check("两台 Base 抢购最后一个名额只成交一笔", winner >= 0 &&
            buys[1 - winner].Code == ErrorCode.InvalidParam && repo.Load(pid).Coin == 100 &&
            repo.Load(pid).Bag.CountOf(5004) == 2 && read($"SELECT COUNT(*) FROM shop_order WHERE pid={pid}") == 1);
        var replayShop = await Buy(other, winner == 0 ? "shop-a" : "shop-b");
        Check("商城重放不重复扣款且区分份数与物品数量", replayShop.Code == 0 && replayShop.Num == 2 &&
            replayShop.Coin == 100 && read($"SELECT SUM(num) FROM shop_order WHERE pid={pid}") == 1 &&
            read($"SELECT SUM(delivered) FROM shop_order WHERE pid={pid}") == 2 &&
            read($"SELECT COUNT(*) FROM item_log WHERE playerId={pid} AND commandId LIKE 'shop-%'") == 2);
        quote.Price = 999; // 同商品的新请求需独立裁决
        Check("余额不足不创建订单", (await Buy(other, "shop-unpaid")).Code == ErrorCode.NotEnoughCoin &&
            read($"SELECT COUNT(*) FROM shop_order WHERE pid={pid}") == 1);
        assets.Unload(pid);
        var supply = await assets.ExecuteAsync(new RpcEnvelope
        {
            Method = (int)RpcMethod.AddItem, CommandId = "ticket-seed", OpId = RpcCodec.MakeOpId(pid, 0, Trace.Next()),
            Payload = RpcCodec.Serialize(new RpcAddItemReq { Tid = 6001, Num = 2 })
        });
        Check("解锁前持有两张券", supply.Code == 0 && repo.Load(pid).Bag.CountOf(6001) == 2);
        async Task<int> Unlock(AssetService service, string key, int item = 101)
        {
            var env = new RpcEnvelope
            {
                Method = (int)RpcMethod.RedeemTicket, CommandId = key, OpId = RpcCodec.MakeOpId(pid, 0, Trace.Next()),
                Payload = RpcCodec.Serialize(new RpcRedeemTicket { Kind = 1, ItemId = item, TicketTid = 6001 })
            };
            var result = await service.ExecuteAsync(env);
            if (result.Code == 503) result = await service.ExecuteAsync(env);
            return result.Code == 0 ? RpcCodec.Deserialize<RpcAck>(result.Payload).Code : result.Code;
        }
        other.Unload(pid);
        var claims = await Task.WhenAll(Unlock(assets, "life-a"), Unlock(other, "life-b"));
        Check("并发解锁只扣一张券，拒绝草稿不写流水", claims.Count(x => x == 0) == 1 &&
            claims.Count(x => x == ErrorCode.InvalidState) == 1 && repo.Load(pid).Bag.CountOf(6001) == 1 &&
            read($"SELECT COUNT(*) FROM player_life WHERE pid={pid}") == 1 &&
            read($"SELECT SUM(deltaNum) FROM item_log WHERE playerId={pid} AND reason='life_unlock'") == -1);
        string paid = claims[0] == 0 ? "life-a" : "life-b";
        Check("解锁原单可查，异参不串单", await Unlock(other, paid) == 0 && await Unlock(assets, paid, 102) == 409 &&
            repo.Load(pid).Bag.CountOf(6001) == 1);
        Check("没有足够券不会生成权益", await Unlock(assets, "life-c", 102) == 0 &&
            await Unlock(assets, "life-d", 103) == ErrorCode.NotEnoughItem &&
            read($"SELECT COUNT(*) FROM player_life WHERE pid={pid}") == 2 && repo.Load(pid).Bag.CountOf(6001) == 0);
        // 竞技场胜负和奖励意图一起提交。模拟战斗进程在调用 Base 之前中断。
        long balance = repo.Load(pid).Coin;
        using var battle = new BattleDb(cs);
        var first = battle.ApplyResult(pid, 10, true, 77, out var prize);
        var loss = battle.ApplyResult(pid, -2, false, 77, out var none);
        var second = battle.ApplyResult(pid, 10, true, 77, out var another);
        Check("胜场积分与两张独立奖励单一起落库，负场不发奖", first.ok && second.ok && loss.ok && none == null &&
            prize.CommandId != another.CommandId && second.wins == 2 && second.losses == 1 && second.score == 18 &&
            read($"SELECT COUNT(*) FROM reward_order WHERE pid={pid} AND claimKey LIKE 'arena:%' AND status=0") == 2);

        Sql($"UPDATE reward_order SET retryAt=0 WHERE commandId IN ('{prize.CommandId}','{another.CommandId}')");
        Sql($"UPDATE reward_order SET payload=X'80' WHERE commandId='{prize.CommandId}'");
        var claimed = await new RewardOrders(cs).ClaimDueAsync();
        var winnerOrder = claimed.Single(o => o.CommandId == another.CommandId);
        Check("坏单不阻塞同批正常奖励且自身执行退避", claimed.All(o => o.CommandId != prize.CommandId) &&
            read($"SELECT attempts FROM reward_order WHERE commandId='{prize.CommandId}'") == 1);
        await Send(winnerOrder);
        await Send(winnerOrder);
        Check("胜场回执丢失重复提交只增加一次金币", repo.Load(pid).Coin == balance + 77 &&
            read($"SELECT COUNT(*) FROM item_log WHERE playerId={pid} AND commandId='{another.CommandId}'") == 1);
        string origin = Convert.ToHexString(RpcCodec.Serialize(prize.Request));
        Sql($"UPDATE reward_order SET payload=UNHEX('{origin}'),retryAt=0 WHERE commandId='{prize.CommandId}'");
        var rescued = (await store.ClaimDueAsync()).Single(o => o.CommandId == prize.CommandId);
        await Send(rescued);
        Check("原始单据恢复后两次胜场各入账一次", repo.Load(pid).Coin == balance + 154 &&
            read($"SELECT COUNT(*) FROM reward_order WHERE pid={pid} AND claimKey LIKE 'arena:%' AND status=1") == 2);
    }
}
