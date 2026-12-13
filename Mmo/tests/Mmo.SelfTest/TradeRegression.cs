using System;
using System.Linq;
using System.Threading.Tasks;
using Mmo.Game.Items;
using Mmo.Server.Core.Base;
using Mmo.Server.Data;
using Mmo.Server.Global;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using MySqlConnector;

namespace Mmo.SelfTest;

internal static partial class Program
{
    private static void TestTradeSettlement()
    {
        var attachment = new MailAttachment(95, 5004, 2, long.MaxValue);
        CheckEq("邮件附件版本化往返", attachment, MailAttachment.Decode(attachment.Encode()));
        CheckEq("历史空信兼容", default(MailAttachment), MailAttachment.Decode(null));
        bool invalid = false;
        try { MailAttachment.Decode(new byte[] { 2, 0 }); }
        catch (FormatException) { invalid = true; }
        Check("损坏附件禁止当空信领取", invalid);
        CheckEq("固定价成交扣税", 95L, RpcTradeSettlement.SellerIncome(100));

        // 仅显式提供测试连接串时执行。使用独立空库，预先应用 schema、m3 至 m20。
        string cs = Environment.GetEnvironmentVariable("MMO_SELFTEST_MYSQL");
        if (string.IsNullOrWhiteSpace(cs)) return;
        var settings = new MySqlConnectionStringBuilder(cs);
        if (settings.Database != "mmo_regression" || settings.Server != "127.0.0.1")
            throw new InvalidOperationException("Expected dedicated local mmo_regression database");
        using var conn = new MySqlConnection(cs);
        conn.Open();
        long Read(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        long id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long buyer = id, seller = id + 1;
        var clocks = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            new ItemIdGen.Sequence(19, new ItemIdClock(cs, 19).Reserve)))).GetAwaiter().GetResult();
        var ids = clocks.SelectMany(seq => Enumerable.Range(0, 17000).Select(_ => seq.Next())).ToHashSet();
        var restartedIds = new ItemIdGen.Sequence(19, new ItemIdClock(cs, 19).Reserve);
        Check("同机器号并发实例、耗尽换段和快速重启物品 ID 不重复", ids.Count == 68000 &&
            !ids.Contains(restartedIds.Next()) && ids.All(n => ItemIdGen.Parse(n).machine == 19));
        using var writer = new MySqlDataWriter(cs);
        var cfg = ItemConfig.Empty;
        var repo = new PlayerDataRepository(cs, cfg);
        using var data = new DataService(cs, writer);
        var assets = new AssetService(repo, data, cfg);
        var db = new GlobalDb(cs);
        var player = new PlayerData { PlayerId = buyer, AccountId = buyer, Name = "b" + buyer, Coin = 300 };
        writer.Write(new[] { DataChange.ForPlayer(player), DataChange.ForPosition(buyer, 9, 23, 24),
            DataChange.ForPlayer(new PlayerData { PlayerId = seller, AccountId = seller, Name = "s" + seller }) });
        var auction = new Auction { Id = id, SellerPid = seller, Tid = 5004, Num = 1, Price = 100,
            InstanceId = id + 5, ExpireAt = now + 600 };
        Check("MySQL 上架", db.SaveAuction(auction));
        var proceeds = new Mail { Id = id, ToPid = seller, Title = "成交", Content = "收入",
            Coin = 95, CreatedAt = now, ExpireAt = now + 600 };
        var goods = new Mail { Id = id + 1, ToPid = buyer, FromPid = seller, Title = "购得", Content = "物品",
            ItemTid = 5004, ItemNum = 1, InstanceId = auction.InstanceId, CreatedAt = now, ExpireAt = now + 600 };
        var buy = new RpcTradeSettlement { AuctionId = id, Coin = -100, Mail = proceeds.ToWrite(), BuyerMail = goods.ToWrite() };
        buy = RpcCodec.Deserialize<RpcTradeSettlement>(RpcCodec.Serialize(buy));

        buy.Mail.Id = buy.BuyerMail.Id;
        Check("第二封邮件主键冲突时整笔回滚", assets.Settle(buyer, buy, "fail") != ErrorCode.Ok &&
            Read($"SELECT status FROM auction WHERE id={id}") == 0 &&
            Read($"SELECT COUNT(*) FROM mail WHERE id={goods.Id}") == 0 && repo.Load(buyer).Coin == 300);
        buy.Mail.Id = proceeds.Id;
        CheckEq("MySQL 固定价成交", ErrorCode.Ok, assets.Settle(buyer, buy, "sale"));
        Check("买家只扣 100，旧资产缓存不覆盖位置", repo.Load(buyer).Coin == 200 && repo.Load(buyer).MapId == 9);
        // 进度/位置的版本守卫：先写新版本，再写"重试的旧快照"，数据库必须保留新值
        var newer = DataChange.ForProgress(buyer, 5, 500);
        var older = DataChange.ForProgress(buyer, 3, 300);
        older.Version = newer.Version - 1;
        writer.Write(new[] { newer });
        writer.Write(new[] { older });
        Check("旧进度不会覆盖新进度", Read($"SELECT progressVersion FROM player WHERE id={buyer}") == newer.Version &&
            Read($"SELECT exp FROM player WHERE id={buyer}") == 500);

        var newPos = DataChange.ForPosition(buyer, 9, 100, 200);
        var oldPos = DataChange.ForPosition(buyer, 1, 1, 2);
        oldPos.Version = newPos.Version - 1;
        writer.Write(new[] { newPos });
        writer.Write(new[] { oldPos });
        Check("旧位置不会覆盖新位置", Read($"SELECT posVersion FROM player WHERE id={buyer}") == newPos.Version &&
            Read($"SELECT posX FROM player WHERE id={buyer}") == 100 && Read($"SELECT mapId FROM player WHERE id={buyer}") == 9);
        var positions = Enumerable.Range(1, 66).Select(i =>
            DataChange.ForPosition(i % 2 == 0 ? buyer : seller, 9, i, -i)).ToArray();
        // 第一段第 64 条与第二段第 66 条同版本，先写入的坐标必须保留。
        positions[65].Version = positions[63].Version;
        var moves = positions.Concat(new[] { oldPos, older, newPos, oldPos }).ToArray();
        CheckEq("位置批写跨段且遇进度变更仍完整确认", moves.Length, writer.Write(moves));
        Check("批内同版本、旧快照和混合变更不覆盖新位置",
            Read($"SELECT COUNT(*) FROM player WHERE (id={buyer} AND posX=64 AND posZ=-64 AND exp=500) " +
                 $"OR (id={seller} AND posX=65 AND posZ=-65)") == 2);
        bool rolledBack = false;
        try
        {
            writer.Write(new[] { DataChange.ForPosition(buyer, 5, 111, 222),
                DataChange.ForPosition(seller, 5, 333, 444), DataChange.ForPlayer(player, -1) });
        }
        catch (InvalidOperationException e) when (e.Message.Contains("Balance conflict")) { rolledBack = true; }
        Check("同事务后续写失败时整批位置回滚", rolledBack &&
            Read($"SELECT COUNT(*) FROM player WHERE (id={buyer} AND posX=64 AND posVersion={positions[63].Version}) " +
                 $"OR (id={seller} AND posX=65 AND posVersion={positions[64].Version})") == 2);
        TestPositionFence(writer, buyer).GetAwaiter().GetResult();
        Check("重复成交不再扣钱", assets.Settle(buyer, buy, "retry") != ErrorCode.Ok && repo.Load(buyer).Coin == 200);
        var restored = new GlobalDb(cs).LoadMails(1);
        Check("重载卖家附件", restored.Single(m => m.Id == id).Coin == 95);
        var mail = restored.Single(m => m.Id == goods.Id);
        Check("重载买家附件", mail.ItemTid == 5004 && mail.ItemNum == 1 && mail.InstanceId == auction.InstanceId);
        var claim = new RpcTradeSettlement { ClaimId = mail.Id, Tid = mail.ItemTid, Num = mail.ItemNum, InstanceId = mail.InstanceId };
        CheckEq("领取物品和状态同事务", ErrorCode.Ok, assets.Settle(buyer, claim, "goods"));
        Check("重复领取不复制", assets.Settle(buyer, claim, "goods2") != ErrorCode.Ok && repo.Load(buyer).Bag.CountOf(5004) == 1);
        CheckEq("领取卖家收入", ErrorCode.Ok, assets.Settle(seller, new RpcTradeSettlement { ClaimId = id, Coin = 95 }, "income"));
        Check("交易守恒，税费 5", repo.Load(seller).Coin + repo.Load(buyer).Coin == 295);
        Check("旧快照不能重开已领邮件", db.SaveMail(proceeds) && Read($"SELECT status FROM mail WHERE id={id}") == 2);
        var cancel = auction.Clone();
        cancel.Status = 2;
        var back = goods.Clone();
        back.Id = id + 3;
        back.ToPid = seller;
        Check("已售拍品拒绝撤销和重复返还", !db.TransitionAuction(cancel, 0, back) &&
            Read($"SELECT COUNT(*) FROM mail WHERE id={back.Id}") == 0);
        var other = auction.Clone();
        other.Id = id + 4;
        other.InstanceId = id + 6;
        Check("MySQL 第二件拍品上架", db.SaveAuction(other));
        other.Status = 3;
        back.InstanceId = other.InstanceId;
        Check("退件冲突时下架回滚", !db.TransitionAuction(other, 0, proceeds) &&
            Read($"SELECT status FROM auction WHERE id={other.Id}") == 0);
        Check("过期下架和退件同时确认", db.TransitionAuction(other, 0, back) &&
            db.LoadMails().Single(m => m.Id == back.Id).InstanceId == other.InstanceId &&
            Read($"SELECT sellerMailId FROM auction WHERE id={other.Id} AND buyerMailId IS NULL") == back.Id);

        var race = auction.Clone();
        race.Id = id + 10;
        race.InstanceId = id + 11;
        Check("并发购买测试拍品上架", db.SaveAuction(race));
        var competitors = new[] { id + 20, id + 21 };
        writer.Write(competitors.Select(pid => DataChange.ForPlayer(new PlayerData
        {
            PlayerId = pid, AccountId = pid, Name = "c" + pid, Coin = 100
        })).ToArray());
        var attempts = competitors.Select((pid, i) => Task.Run(() =>
        {
            var revenue = proceeds.Clone();
            revenue.Id = id + 20 + i * 2;
            var delivery = goods.Clone();
            delivery.Id = revenue.Id + 1;
            delivery.ToPid = pid;
            delivery.InstanceId = race.InstanceId;
            var settlement = new RpcTradeSettlement
            {
                AuctionId = race.Id, Coin = -100, Mail = revenue.ToWrite(), BuyerMail = delivery.ToWrite()
            };
            return assets.Settle(pid, settlement, "race");
        })).ToArray();
        int[] results = Task.WhenAll(attempts).GetAwaiter().GetResult();
        Check("两个买家同时购买仅一人成交", results.Count(code => code == ErrorCode.Ok) == 1);
        int winner = Array.IndexOf(results, ErrorCode.Ok);
        Check("赢家扣款、输家余额不变，只有两封邮件", winner >= 0 &&
            Read($"SELECT buyerPid FROM auction WHERE id={race.Id}") == competitors[winner] &&
            repo.Load(competitors[winner]).Coin == 0 && repo.Load(competitors[1 - winner]).Coin == 100 &&
            Read($"SELECT COUNT(*) FROM mail WHERE id BETWEEN {id + 20} AND {id + 23}") == 2);

        using var stale = new AssetService(repo, data, cfg);
        stale.Get(buyer);
        var sent = new Mail { Id = id + 2, ToPid = seller, FromPid = buyer, Coin = 8, CreatedAt = now, ExpireAt = now + 600 };
        Check("寄送金币扣发件人余额", assets.Settle(buyer, new RpcTradeSettlement { Coin = -8, Mail = sent.ToWrite() },
            "send") == ErrorCode.Ok && repo.Load(buyer).Coin == 192);
        Check("旧余额快照拒绝覆盖新扣款", stale.AddCoin(buyer, 1, "stale", "old") != ErrorCode.Ok &&
            repo.Load(buyer).Coin == 192);
        Check("商城同事务保留双流水", assets.ApplyReward(buyer, -3, 5005, 1, "shop", "shop") == ErrorCode.Ok &&
            Read($"SELECT COUNT(*) FROM item_log WHERE playerId={buyer} AND traceId='shop'") == 2);
        TestAssetCommands(cs, buyer + 101, Read).GetAwaiter().GetResult();
        TestRewardOrders(cs, buyer + 102, conn, Read).GetAwaiter().GetResult();

        long lot = id + 200, a = lot + 1, b = lot + 2;
        writer.Write(new[] { a, b }.Select(pid => DataChange.ForPlayer(new PlayerData
        {
            PlayerId = pid, AccountId = pid, Name = "bid" + pid, Coin = 1000
        })).ToArray());
        var listing = new Auction { Id = lot, SellerPid = seller, InstanceId = lot + 10, Tid = 5004, Num = 1,
            Price = 100, Mode = 1, BuyoutPrice = 500, ExpireAt = now + 600 };
        Check("创建待竞价拍品", db.SaveAuction(listing));
        RpcEnvelope Bid(long pid, string key, BidSettlement bid) => new()
        {
            Method = (int)RpcMethod.CommitBid, CommandId = key, OpId = RpcCodec.MakeOpId(pid, 0, Trace.Next()),
            Payload = RpcCodec.Serialize(bid)
        };
        var initial = new BidSettlement { AuctionId = lot, Price = 100 };
        var orders = new BidOrders(cs);
        orders.ReserveAsync("a", a, initial).GetAwaiter().GetResult();
        orders.ReserveAsync("b", b, initial).GetAwaiter().GetResult();
        var outcomes = Task.WhenAll(assets.ExecuteAsync(Bid(a, "a", initial)), assets.ExecuteAsync(Bid(b, "b", initial)))
            .GetAwaiter().GetResult();
        Check("两个并发出价只成功冻结一次", outcomes.All(o => o.Code == 0) &&
            outcomes.Count(o => RpcCodec.Deserialize<RpcAck>(o.Payload).Code == 0) == 1 &&
            outcomes.Count(o => RpcCodec.Deserialize<RpcAck>(o.Payload).Code == ErrorCode.AuctionSold) == 1 &&
            repo.Load(a).Coin + repo.Load(b).Coin == 1900);
        long prior = Read($"SELECT curBidder FROM auction WHERE id={lot}");
        long high = prior == a ? b : a;
        var loser = Bid(high, high == a ? "a" : "b", initial);
        var staleResult = assets.ExecuteAsync(loser).GetAwaiter().GetResult();
        Check("抢价失败有确定收据，重复不冻结", staleResult.Code == 0 &&
            RpcCodec.Deserialize<RpcAck>(staleResult.Payload).Code == ErrorCode.AuctionSold && repo.Load(high).Coin == 1000);
        var item = goods.Clone();
        item.ToPid = high;
        item.InstanceId = listing.InstanceId;
        item.Id = lot + 1;
        var sale = new BidSettlement { AuctionId = lot, Price = 500, PreviousCount = 1, PreviousBidder = prior,
            PreviousBid = 100, SellerMail = new Mail { Id = item.Id, ToPid = seller, Title = "sale", Content = "sale",
                Coin = 475, CreatedAt = now, ExpireAt = now + 600 }.ToWrite(), BuyerMail = item.ToWrite() };
        var failed = assets.ExecuteAsync(Bid(high, "broken", sale)).GetAwaiter().GetResult();
        Check("买断邮件冲突时拍品、余额、退款单一起回滚", failed.Code != 0 &&
            Read($"SELECT bidCount FROM auction WHERE id={lot}") == 1 && repo.Load(high).Coin == 1000 &&
            Read($"SELECT COUNT(*) FROM reward_order WHERE commandId='{sale.RefundId}'") == 0);
        sale.SellerMail.Id = lot;
        Check("缺少 Trade 原单时整笔买断回滚", assets.ExecuteAsync(Bid(high, "missing-intent", sale))
            .GetAwaiter().GetResult().Code != 0 && repo.Load(high).Coin == 1000 &&
            Read($"SELECT COUNT(*) FROM mail WHERE id IN ({lot},{lot+1})") == 0);
        orders.ReserveAsync("buyout", high, sale).GetAwaiter().GetResult();
        orders.ReserveAsync("buyout", high, sale).GetAwaiter().GetResult();
        bool conflict = false;
        try { orders.ReserveAsync("buyout", high, initial).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { conflict = true; }
        var open = new BidOrders(cs).LoadPending().Single(x => x.Bid.AuctionId == lot);
        Check("重复预留只保留原始意图，重启找回买断邮件号", conflict && open.Id == "buyout" &&
            open.Pid == high && open.Bid.BuyerMail.Id == lot + 1 && open.Bid.SellerMail.Id == lot);
        var buyout = Bid(high, open.Id, open.Bid);
        assets.ExecuteAsync(buyout).GetAwaiter().GetResult();
        var result = assets.ExecuteAsync(buyout).GetAwaiter().GetResult();
        Check("买断重放不重复扣款且仅生成两封邮件", result.Code == 0 && repo.Load(high).Coin == 500 &&
            Read($"SELECT COUNT(*) FROM mail WHERE id IN ({lot},{lot+1})") == 2 &&
            Read($"SELECT buyerPid FROM auction WHERE id={lot} AND sellerMailId={lot} AND buyerMailId={lot+1}") == high);
        Check("竞价原单状态与收据一致，重启不重新领取已结算单",
            !orders.LoadPending().Any(x => x.Bid.AuctionId == lot) &&
            Read($"SELECT COUNT(*) FROM bid_order WHERE auctionId={lot} AND status=1") == 2 &&
            Read($"SELECT COUNT(*) FROM bid_order WHERE auctionId={lot} AND status=2") == 1);
        using var due = conn.CreateCommand();
        due.CommandText = $"UPDATE reward_order SET retryAt=0 WHERE commandId='{sale.RefundId}'";
        due.ExecuteNonQuery();
        var refund = new RewardOrders(cs).ClaimDueAsync().GetAwaiter().GetResult().Single(o => o.CommandId == sale.RefundId);
        var command = new RpcEnvelope { Method = (int)RpcMethod.GrantReward, CommandId = refund.CommandId,
            OpId = RpcCodec.MakeOpId(prior, 0, Trace.Next()), Payload = RpcCodec.Serialize(refund.Request) };
        using var restarted = new AssetService(repo, data, ItemConfig.Empty);
        restarted.ExecuteAsync(command).GetAwaiter().GetResult();
        restarted.ExecuteAsync(command).GetAwaiter().GetResult();
        long income = new GlobalDb(cs).LoadMails().Single(m => m.Id == lot).Coin;
        Check("重启恢复上家退款，买家余额、卖家邮件和税款守恒", repo.Load(prior).Coin == 1000 &&
            income == 475 && repo.Load(a).Coin + repo.Load(b).Coin + income + 25 == 2000);
    }

    private sealed class RejectAsset : IDataWriter, IAssetWriter
    {
        public int Write(System.Collections.Generic.IReadOnlyList<DataChange> batch) => throw new InvalidOperationException();
        public Task<AssetReceipt> SubmitAsync(AssetBatchWire batch)
            => throw new AssetNotAdmittedException(503);
    }

    private sealed class LostAssetReply : IDataWriter, IAssetWriter
    {
        private readonly MySqlDataWriter _writer;
        public LostAssetReply(MySqlDataWriter writer) => _writer = writer;
        public int Write(System.Collections.Generic.IReadOnlyList<DataChange> batch) => _writer.Write(batch);
        public async Task<AssetReceipt> SubmitAsync(AssetBatchWire batch)
        {
            var wire = RpcCodec.Deserialize<AssetBatchWire>(RpcCodec.Serialize(batch));
            await _writer.SubmitAsync(wire);
            throw new TimeoutException("commit succeeded but reply was lost");
        }
    }

    private static async Task TestPositionFence(MySqlDataWriter writer, long buyer)
    {
        var row = new PositionRow { PlayerId = buyer, Epoch = 22, Sequence = 2, MapId = 1, X = 117.17118f, Z = -9.162843f };
        Check("位置接管拒绝回退", await writer.FenceAsync(buyer, 22) && !await writer.FenceAsync(buyer, 21));
        Check("位置提交", (await writer.SaveAsync(new[] { row }))[0] == PositionStatus.Committed);
        Check("相同接管不重置进度", await writer.FenceAsync(buyer, 22) &&
            (await writer.SaveAsync(new[] { row with { Sequence = 1 } }))[0] == PositionStatus.Superseded);
        Check("位置重复、同版本冲突", (await writer.SaveAsync(new[] { row }))[0] == PositionStatus.Committed &&
            (await writer.SaveAsync(new[] { row with { X = 44 } }))[0] == PositionStatus.Conflict);
        Check("接管后旧最终位置失效", await writer.FenceAsync(buyer, 23) &&
            (await writer.SaveAsync(new[] { row with { Sequence = RpcSavePosReq.Final } }))[0] == PositionStatus.Superseded);
        var final = row with { Epoch = 23, Sequence = RpcSavePosReq.Final };
        var results = await writer.SaveAsync(new[] { final, row with { PlayerId = long.MaxValue } });
        Check("离场逐行验证", results.SequenceEqual(new[] { PositionStatus.Committed, PositionStatus.Missing }));
        writer.Write(new[] { DataChange.ForPosition(buyer, 1, 11, 11) });
        Check("旧协议无法覆盖已接管位置", (await writer.SaveAsync(new[] { final }))[0] == PositionStatus.Committed);
    }

    private static async Task TestAssetCommands(string cs, long pid, Func<string, long> read)
    {
        using var writer = new MySqlDataWriter(cs);
        var cfg = new ItemConfig { Items = new[] { new ItemDef { Tid = 5004, MaxStack = 10 } } }.Build();
        var repo = new PlayerDataRepository(cs, cfg);
        using var data = new DataService(cs, writer);
        using var lostData = new DataService(cs, new LostAssetReply(writer));
        using var first = new AssetService(repo, lostData, cfg);
        using var second = new AssetService(repo, data, cfg);
        var p = new PlayerData { PlayerId = pid, AccountId = pid, Name = "a" + pid, Coin = 100, Exp = 100 };
        p.AddItem(5004, 1, cfg, out var stack);
        writer.Write(new[] { DataChange.ForPlayer(p), DataChange.ForItem(pid, stack) });
        RpcEnvelope Command(string id, RpcMethod method, Mmo.Shared.Protocol.IMessage req) => new()
        {
            Method = (int)method, CommandId = id, OpId = RpcCodec.MakeOpId(pid, 0, "same-trace"),
            Payload = RpcCodec.Serialize(req)
        };
        using (var rejectedData = new DataService(cs, new RejectAsset()))
        using (var busy = new AssetService(repo, rejectedData, cfg))
        {
            var cached = busy.Get(pid);
            var refused = await busy.ExecuteAsync(Command("not-admitted", RpcMethod.AddCoin,
                new RpcAddCoinReq { Delta = 1 }));
            Check("准入拒绝保留原缓存及命令号", refused.Outcome == AssetOutcome.Rejected &&
                refused.Code == 503 && refused.CommandId == "not-admitted" &&
                ReferenceEquals(cached, busy.Get(pid)) && cached.Coin == 100 &&
                await repo.FindCommandAsync(pid, "not-admitted") == null);
        }
        // 同一个在线玩家的击杀与副本交叉，必须基于同一份剩余经验累计。
        var gain = Command("gain1", RpcMethod.GainExp, new RpcGainExpReq { Exp = 10, Level = 999 });
        var rewardExp = Command("dungeon", RpcMethod.GrantReward, new RpcGrantRewardReq { Exp = 20, Reason = "dungeon_clear" });
        var gain2 = Command("gain2", RpcMethod.GainExp, new RpcGainExpReq { Exp = 5 });
        await second.ExecuteAsync(gain);
        await second.ExecuteAsync(rewardExp);
        var progress = await second.ExecuteAsync(gain2);
        var committed = RpcCodec.Deserialize<RpcProgressResult>(progress.Payload);
        Check("击杀和副本交叉写入 100+10+20+5=135", progress.Code == 0 && committed.Exp == 135 &&
            committed.Level == 1 && repo.Load(pid).Exp == 135 && second.Get(pid).Exp == 135);
        var again = await second.ExecuteAsync(gain);
        Check("旧击杀回放不覆盖新经验", RpcCodec.Deserialize<RpcProgressResult>(again.Payload).Exp == 110 &&
            second.Get(pid).Exp == 135);
        var next = await second.ExecuteAsync(Command("level", RpcMethod.GrantReward, new RpcGrantRewardReq { Exp = 420 }));
        second.Unload(pid);
        var reloaded = await second.GetAsync(pid);
        var spatial = await new BaseService(new MySqlPlayerStore(cs), data).GetSpatialAsync(pid, 1);
        Check("跨两级重登保留经验余量", next.Code == 0 && reloaded.Level == 3 && reloaded.Exp == 5
            && spatial.Level == 3 && spatial.Exp == 5);
        var beforePickup = reloaded.AssetVersion;

        var pickup = Command("pick", RpcMethod.PickupGrant, new RpcAddItemReq { Tid = 5004, Num = 2 });
        second.Get(pid);
        var confirmed = await first.ExecuteAsync(pickup);
        Check("提交后丢回包按原单查回真实堆叠 ID", confirmed.Code == 0 &&
            RpcCodec.Deserialize<RpcAck>(confirmed.Payload).InstanceId == stack.Id && repo.Load(pid).Bag.CountOf(5004) == 3);
        var reward = Command("reward", RpcMethod.GrantReward, new RpcGrantRewardReq { Coin = -30, Tid = 5004, Num = 1 });
        Check("旧资产版本不能覆盖已入账物品", (await second.ExecuteAsync(reward)).Code != 0 &&
            repo.Load(pid).Coin == 100 && await repo.FindCommandAsync(pid, "reward") == null);
        var repeated = await second.ExecuteAsync(pickup);
        Check("换 Base 实例后重放原始回包", repeated.Code == 0 && repeated.Payload.SequenceEqual(confirmed.Payload)
            && repo.Load(pid).Bag.CountOf(5004) == 3);
        var conflict = Command("pick", RpcMethod.PickupGrant, new RpcAddItemReq { Tid = 5004, Num = 3 });
        Check("同单异参拒绝", (await second.ExecuteAsync(conflict)).Code == 409);
        var concurrently = await Task.WhenAll(first.ExecuteAsync(reward), second.ExecuteAsync(reward));
        var after = repo.Load(pid);
        Check("两个 Base 并发提交同一命令只发一次", concurrently.All(x => x.Code == 0)
            && after.Coin == 70 && after.Bag.CountOf(5004) == 4 && after.AssetVersion == beforePickup + 2);
        Check("相同 trace 不同命令分别记录，单笔保留物品和金币两条流水",
            read($"SELECT COUNT(*) FROM item_log WHERE playerId={pid} AND commandId='reward'") == 2 &&
            read($"SELECT COUNT(*) FROM item_log WHERE playerId={pid} AND commandId='pick'") == 1);
        var insufficient = Command("insufficient", RpcMethod.AddCoin, new RpcAddCoinReq { Delta = -80 });
        var rejected = await second.ExecuteAsync(insufficient);
        var deposit = Command("deposit", RpcMethod.AddCoin, new RpcAddCoinReq { Delta = 20 });
        var credited = await second.ExecuteAsync(deposit);
        var repeatedDeposit = await first.ExecuteAsync(deposit);
        Check("正向金币合并开关及丢回包重放", credited.Code == 0 && repeatedDeposit.Code == 0 &&
            repo.Load(pid).Coin == 90 && writer.FusedCoins == (Environment.GetEnvironmentVariable("MMO_COIN_FUSED") == "0" ? 0 : 1));
        Check("同一加币单号不同金额拒绝", (await second.ExecuteAsync(Command("deposit", RpcMethod.AddCoin,
            new RpcAddCoinReq { Delta = 21 }))).Code == 409 && repo.Load(pid).Coin == 90);
        var replay = await second.ExecuteAsync(insufficient);
        Check("余额变化后重试仍返回首次拒绝", rejected.Code == 0 &&
            RpcCodec.Deserialize<RpcAck>(rejected.Payload).Code == ErrorCode.NotEnoughCoin &&
            rejected.Payload.SequenceEqual(replay.Payload) && repo.Load(pid).Coin == 90);
        // 构造余额过期但版本匹配的草稿，验证条件更新失败时收据与流水均回滚。
        var mismatch = Command("stale-coin", RpcMethod.AddCoin, new RpcAddCoinReq { Delta = 3, Reason = "stale" });
        var snapshot = repo.Load(pid);
        snapshot.Coin = 94;
        var staleWrite = new AssetBatchWire
        {
            Receipt = new AssetReceipt { PlayerId = pid, CommandId = mismatch.CommandId, Method = mismatch.Method,
                Version = snapshot.AssetVersion + 1, RequestHash = System.Security.Cryptography.SHA256.HashData(mismatch.Payload),
                Result = RpcCodec.Serialize(new RpcAck()) },
            Changes = new[] { DataWireConvert.ToWire(DataChange.ForPlayer(snapshot, 91)),
                DataWireConvert.ToWire(DataChange.ForLog(AssetLogEntry.Coin("stale", pid, 3, "stale"))) }
        };
        bool rolledBack = false;
        try { await writer.SubmitAsync(staleWrite); }
        catch (InvalidOperationException) { rolledBack = true; }
        Check("加币余额冲突回滚版本收据和流水", rolledBack && repo.Load(pid).Coin == 90 &&
            repo.Load(pid).AssetVersion == snapshot.AssetVersion && await repo.FindCommandAsync(pid, "stale-coin") == null &&
            read($"SELECT COUNT(*) FROM item_log WHERE playerId={pid} AND commandId='stale-coin'") == 0);
        var lookup = await second.QueryAsync(pickup);
        Check("按玩家和单号查询已提交结果", lookup.Code == 0 &&
            RpcCodec.Deserialize<AssetReceipt>(lookup.Payload).Result.SequenceEqual(confirmed.Payload));
        var unknown = Command("missing", RpcMethod.AssetResult, null);
        Check("查无记录不当作业务拒绝", (await second.QueryAsync(unknown)).Code == 404);
        var broken = Command("broken", RpcMethod.TradeSettlement, new RpcTradeSettlement
            { ClaimId = long.MaxValue, Coin = 7 });
        long version = repo.Load(pid).AssetVersion;
        Check("业务单据冲突时命令、版本与资产一起回滚", (await second.ExecuteAsync(broken)).Code != 0
            && await repo.FindCommandAsync(pid, "broken") == null && repo.Load(pid).AssetVersion == version
            && repo.Load(pid).Coin == 90);

        // 故意让托管的最后一条流水触发唯一键冲突。这时拍品已插入，物品也已删除，必须整笔回滚。
        var listing = new RpcEscrowReq { InstanceId = stack.Id, AuctionId = pid + 900, Price = 90,
            ExpireAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600 };
        var order = new TradeOrder(pid, "trd-sell", "sell", new byte[32], listing);
        var orders = new TradeOrders(cs);
        await orders.ReserveAsync(order);
        await orders.ReserveAsync(order);
        var sell = Command(order.Id, order.Method, order.Request);
        using var fixture = new MySqlConnection(cs);
        await fixture.OpenAsync();
        using var conflictLog = fixture.CreateCommand();
        conflictLog.CommandText = @"INSERT INTO item_log(playerId,op,deltaCoin,createdAt,commandId,entryNo)
VALUES(@pid,1,0,UNIX_TIMESTAMP(),'trd-sell',1)";
        conflictLog.Parameters.AddWithValue("@pid", pid);
        await conflictLog.ExecuteNonQueryAsync();
        long row = conflictLog.LastInsertedId;
        try
        {
            var failed = await second.ExecuteAsync(sell);
            Check("上架末步写流水冲突，拍品、背包、版本、命令原子回滚", failed.Code != 0 &&
                read($"SELECT COUNT(*) FROM auction WHERE id={listing.AuctionId}") == 0 &&
                repo.Load(pid).Bag.CountOf(5004) == 4 && repo.Load(pid).AssetVersion == version &&
                await repo.FindCommandAsync(pid, order.Id) == null);
        }
        finally
        {
            conflictLog.CommandText = "DELETE FROM item_log WHERE id=@row AND playerId=@pid AND commandId='trd-sell'";
            conflictLog.Parameters.AddWithValue("@row", row);
            if (await conflictLog.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Fixture cleanup failed");
        }
        var restored = new TradeOrders(cs).LoadPending().Single(o => o.Pid == pid && o.Id == order.Id);
        using var afterRestart = new AssetService(repo, lostData, cfg);
        var submitted = await afterRestart.ExecuteAsync(Command(restored.Id, restored.Method, restored.Request));
        var repeatedSale = await second.ExecuteAsync(sell);
        Check("恢复原单且提交回包丢失，重放上架只扣一次", submitted.Code == 0 && repeatedSale.Code == 0 &&
            RpcCodec.Deserialize<RpcEscrowResp>(submitted.Payload).Num == 4 &&
            submitted.Payload.SequenceEqual(repeatedSale.Payload) && repo.Load(pid).Bag.CountOf(5004) == 0 &&
            read($"SELECT COUNT(*) FROM auction WHERE id={listing.AuctionId} AND sellerPid={pid} AND num=4") == 1 &&
            (await orders.FindAsync(pid, order.Id))?.ResultCode == 0);
        var mail = new Mail { Id = pid + 990, FromPid = pid, ToPid = pid, Title = "重放", Coin = 9,
            Content = "", CreatedAt = listing.ExpireAt - 600, ExpireAt = listing.ExpireAt };
        var send = new TradeOrder(pid, "trd-send", "send", new byte[32],
            new RpcTradeSettlement { Mail = mail.ToWrite(), Coin = -mail.Coin });
        await orders.ReserveAsync(send);
        var savedSend = new TradeOrders(cs).LoadPending().Single(o => o.Pid == pid && o.Id == send.Id);
        var sent = await second.ExecuteAsync(Command(savedSend.Id, savedSend.Method, savedSend.Request));
        Check("发件使用恢复的邮件号与原扣款金额", sent.Code == 0 && repo.Load(pid).Coin == 81 &&
            read($"SELECT COUNT(*) FROM mail WHERE id={mail.Id} AND fromPid={pid}") == 1 &&
            (await orders.FindAsync(pid, send.Id))?.ResultCode == 0);

        long customer = pid + 940;
        writer.Write(new[] { DataChange.ForPlayer(new PlayerData { PlayerId = customer, AccountId = customer,
            Name = "t" + customer, Coin = 100 }) });
        var income = new Mail { Id = mail.Id + 1, ToPid = pid, Title = "成交", Coin = 86,
            CreatedAt = mail.CreatedAt, ExpireAt = mail.ExpireAt };
        var goods = new Mail { Id = mail.Id + 2, FromPid = pid, ToPid = customer, Title = "购得",
            ItemTid = 5004, ItemNum = 4, InstanceId = stack.Id, CreatedAt = mail.CreatedAt, ExpireAt = mail.ExpireAt };
        var buy = new TradeOrder(customer, "trd-buy", "buy", new byte[32], new RpcTradeSettlement
            { AuctionId = listing.AuctionId, Coin = -90, Mail = income.ToWrite(), BuyerMail = goods.ToWrite() });
        Check("空正文交易邮件存储前后保持同一请求摘要", RpcCodec.Serialize(buy.Request)
            .SequenceEqual(RpcCodec.Serialize(RpcCodec.Deserialize<RpcTradeSettlement>(RpcCodec.Serialize(buy.Request)))));
        await orders.ReserveAsync(buy);
        var savedBuy = new TradeOrders(cs).LoadPending().Single(o => o.Pid == customer && o.Id == buy.Id);
        var purchase = new RpcEnvelope { Method = (int)savedBuy.Method, CommandId = savedBuy.Id,
            OpId = RpcCodec.MakeOpId(customer, 0, Trace.Next()), Payload = RpcCodec.Serialize(savedBuy.Request) };
        var paid = await afterRestart.ExecuteAsync(purchase);
        var duplicate = await second.ExecuteAsync(purchase);
        Check("恢复固定价原单并跨 Base 重放只产生一组邮件", paid.Code == 0 && duplicate.Code == 0 &&
            RpcCodec.Deserialize<RpcAck>(paid.Payload).Code == 0 && repo.Load(customer).Coin == 10 &&
            read($"SELECT COUNT(*) FROM mail WHERE id IN ({income.Id},{goods.Id})") == 2 &&
            read($"SELECT buyerPid FROM auction WHERE id={listing.AuctionId} AND sellerMailId={income.Id} AND buyerMailId={goods.Id}") == customer &&
            (await orders.FindAsync(customer, buy.Id))?.ResultCode == 0);

        // 批次先完成第一封，模拟服务退出后再按原快照完成其他附件。
        var batch = await orders.ReserveClaimAsync(pid, "partial", 0, new[] { income, mail });
        RpcEnvelope Claim(TradeOrder entry) => Command(entry.Id, entry.Method, entry.Request);
        var one = await second.ExecuteAsync(Claim(batch.Entries[0]));
        var recovered = await new TradeOrders(cs).FindClaimAsync(pid, "partial");
        Check("批次中断后保持首次领取清单和每封结果", one.Code == 0 && recovered.Entries.Length == 2 &&
            recovered.Entries[0].ResultCode == 0 && recovered.Entries[1].ResultCode == null &&
            recovered.Entries[0].Id == batch.Entries[0].Id && recovered.Entries[1].Id == batch.Entries[1].Id);
        using var resume = new AssetService(repo, lostData, cfg);
        var two = await resume.ExecuteAsync(Claim(recovered.Entries[1]));
        var replayOne = await resume.ExecuteAsync(Claim(recovered.Entries[0]));
        Check("批次恢复和重复领取只入账一次", two.Code == 0 && replayOne.Code == 0 && repo.Load(pid).Coin == 176 &&
            (await orders.FindClaimAsync(pid, "partial")).Entries.All(o => o.ResultCode == 0));
        var overlapping = await orders.ReserveClaimAsync(pid, "overlap", mail.Id, new[] { mail });
        var denied = await resume.ExecuteAsync(Claim(overlapping.Entries[0]));
        Check("不同批次抢领同一封信落拒绝收据", denied.Code == 0 &&
            RpcCodec.Deserialize<RpcAck>(denied.Payload).Code == ErrorCode.MailAlreadyClaimed &&
            (await orders.FindClaimAsync(pid, "overlap")).Entries[0].ResultCode == ErrorCode.MailAlreadyClaimed &&
            repo.Load(pid).Coin == 176);
        var itemClaim = await orders.ReserveClaimAsync(customer, "goods", goods.Id, new[] { goods });
        var entry = itemClaim.Entries.Single();
        var delivery = await resume.ExecuteAsync(new RpcEnvelope { Method = (int)entry.Method, CommandId = entry.Id,
            OpId = RpcCodec.MakeOpId(customer, 0, Trace.Next()), Payload = RpcCodec.Serialize(entry.Request) });
        Check("领件物品与原附件数量一致", delivery.Code == 0 && repo.Load(customer).Bag.CountOf(5004) == 4);
        var full = Enumerable.Range(1, 51).Select(i => new Mail { Id = i, ToPid = customer }).ToArray();
        bool rejectedSize = false;
        try { await orders.ReserveClaimAsync(customer, "large", 0, full); }
        catch (ArgumentException) { rejectedSize = true; }
        Check("51 封越界在持久化前拒绝", rejectedSize && await orders.FindClaimAsync(customer, "large") == null);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MMO_GT_SQL")))
            await TestReceiptArchiveAsync(cs, pid, repo, pickup, confirmed.Payload, conflict, insufficient);
    }
}
