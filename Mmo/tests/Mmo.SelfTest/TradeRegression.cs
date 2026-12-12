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

        // 仅显式提供测试连接串时执行。使用独立空库，预先应用 schema、m3、m4、m13、m14。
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
            db.LoadMails().Single(m => m.Id == back.Id).InstanceId == other.InstanceId);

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

    private static async Task TestAssetCommands(string cs, long pid, Func<string, long> read)
    {
        using var writer = new MySqlDataWriter(cs);
        var cfg = new ItemConfig { Items = new[] { new ItemDef { Tid = 5004, MaxStack = 10 } } }.Build();
        var repo = new PlayerDataRepository(cs, cfg);
        using var data = new DataService(cs, writer);
        using var lostData = new DataService(cs, new LostAssetReply(writer));
        using var first = new AssetService(repo, lostData, cfg);
        using var second = new AssetService(repo, data, cfg);
        var p = new PlayerData { PlayerId = pid, AccountId = pid, Name = "a" + pid, Coin = 100 };
        p.AddItem(5004, 1, cfg, out var stack);
        writer.Write(new[] { DataChange.ForPlayer(p), DataChange.ForItem(pid, stack) });
        RpcEnvelope Command(string id, RpcMethod method, Mmo.Shared.Protocol.IMessage req) => new()
        {
            Method = (int)method, CommandId = id, OpId = RpcCodec.MakeOpId(pid, 0, "same-trace"),
            Payload = RpcCodec.Serialize(req)
        };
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
            && after.Coin == 70 && after.Bag.CountOf(5004) == 4 && after.AssetVersion == 2);
        Check("相同 trace 不同命令分别记录，单笔保留物品和金币两条流水",
            read($"SELECT COUNT(*) FROM item_log WHERE playerId={pid} AND commandId='reward'") == 2 &&
            read($"SELECT COUNT(*) FROM item_log WHERE playerId={pid} AND commandId='pick'") == 1);
        var insufficient = Command("insufficient", RpcMethod.AddCoin, new RpcAddCoinReq { Delta = -80 });
        var rejected = await second.ExecuteAsync(insufficient);
        await second.ExecuteAsync(Command("deposit", RpcMethod.AddCoin, new RpcAddCoinReq { Delta = 20 }));
        var replay = await second.ExecuteAsync(insufficient);
        Check("余额变化后重试仍返回首次拒绝", rejected.Code == 0 &&
            RpcCodec.Deserialize<RpcAck>(rejected.Payload).Code == ErrorCode.NotEnoughCoin &&
            rejected.Payload.SequenceEqual(replay.Payload) && repo.Load(pid).Coin == 90);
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
    }
}
