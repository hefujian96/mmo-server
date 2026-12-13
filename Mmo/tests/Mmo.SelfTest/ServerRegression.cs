using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Game.Items;
using Mmo.Server.Core.Base;
using Mmo.Server.Data;
using Mmo.Server.Scene;
using Mmo.Shared.Common;
using Mmo.Shared.Concurrency;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using Mmo.Shared.Redis;
using ProtoBuf;

namespace Mmo.SelfTest;

internal static partial class Program
{
    private sealed class RecordingWriter : IDataWriter
    {
        public readonly List<DataBatchWire> Batches = new();
        public int Attempts;
        public int FailAt;
        public Action DuringWrite;

        public int Write(IReadOnlyList<DataChange> batch)
        {
            DuringWrite?.Invoke();
            if (++Attempts == FailAt) throw new InvalidOperationException("injected write failure");
            Batches.Add(new DataBatchWire { Changes = batch.Select(DataWireConvert.ToWire).ToArray() });
            return batch.Count;
        }
    }

    private static void TestDataDelivery()
    {
        var sink = new RecordingWriter();
        using var data = new DataService("", sink);
        data.Enqueue(DataChange.ForLog(AssetLogEntry.Coin("sale", 42, -300, "shop_buy")));
        data.Enqueue(DataChange.ForLog(AssetLogEntry.Item("sale", 42, AssetOp.Gain, 77, 5004, 1, "shop_buy")));
        var player = new PlayerData { PlayerId = 42, Coin = 1000 };
        data.Enqueue(DataChange.ForPlayer(player));
        player.Coin = 700;
        var item = new ItemInstance { Id = 10, Tid = 1, Num = 2, Affixes = new byte[] { 9 } };
        data.Enqueue(DataChange.ForItem(42, item));
        item.Affixes[0] = 0;
        item.Num = 1;
        CheckEq("流水和快照共四条", 4, data.FlushOnce());
        var saved = sink.Batches.Single().Changes;
        CheckEq("同一玩家同一 trace 两笔流水", 2, saved.Count(c => c.Log != null));
        CheckEq("金币按入队时快照写入", 1000L, saved.Single(c => c.Player != null).Player.Coin);
        Check("词条和数量按入队时快照写入", saved.Any(c => c.Item?.Affixes[0] == 9 && c.Item.Num == 2));

        sink.FailAt = sink.Attempts + 1;
        data.Enqueue(DataChange.ForProgress(42, 3, 100));
        Check("失败保留队列", data.FlushOnce() == 0 && data.Pending == 1);
        data.Enqueue(DataChange.ForProgress(42, 3, 200));
        data.FlushOnce();
        CheckEq("旧经验不能覆盖新值", 200L, sink.Batches.Last().Changes.Single().Exp);

        data.Enqueue(DataChange.ForPosition(42, 1, 0, 0));
        sink.DuringWrite = () => data.Enqueue(DataChange.ForPosition(42, 2, 4, 5));
        data.FlushOnce();
        sink.DuringWrite = null;
        CheckEq("提交过程中收到的同键更新保留", 1, data.Pending);
        data.FlushOnce();
        CheckEq("后续位置成功写入", 2, sink.Batches.Last().Changes.Single().MapId);
        data.Enqueue(DataChange.ForItem(42, item));
        data.WriteUrgent(DataChange.ForItemDelete(item.Id));
        CheckEq("紧急删除后不会重放旧物品", 0, data.Pending);

        sink.Batches.Clear();
        for (int i = 1; i <= 2000; i++)
            data.Enqueue(DataChange.ForPlayer(new PlayerData
            {
                PlayerId = i, AccountId = i, Name = "test" + i, Hp = 100, Mp = 50, Coin = 1000, X = 1.5f, Z = 2.5f
            }));
        sink.FailAt = sink.Attempts + 2;
        int first = data.FlushOnce();
        Check("第二个分包失败仅保留未确认记录", first > 0 && first < 2000 && data.Pending == 2000 - first);
        data.FlushAll();
        var keys = sink.Batches.SelectMany(b => b.Changes).Select(c => c.Key).ToArray();
        Check("分包重试不漏不重", keys.Length == 2000 && keys.Distinct().Count() == 2000);
        Check("各批实际 protobuf 大小不超过 RPC 限制",
            sink.Batches.All(b => Serializer.Measure(b).Length <= RpcClient.MaxPayloadBytes));
        var before = DataChange.ForPosition(42, 1, 10, 0);
        var after = DataChange.ForPosition(42, 1, 20, 0);
        data.Enqueue(after);
        Check("位置拒绝倒序版本", data.Enqueue(before) == Ack.Stale);
        data.FlushOnce();
        CheckEq("保留较新快照", 20f, sink.Batches.Last().Changes.Single().X);
        var svc = new BaseService(null, data);
        for (int i = 1; i <= DataService.HighWatermark; i++) svc.SavePosition(i, 1, i, 0);
        Check("位置队列满透传拒绝且允许合并", svc.SavePosition(20001, 1, 0, 0) == Ack.Busy &&
            svc.SavePosition(1, 1, 77, 0) == Ack.Accepted);
        data.FlushAll();
        item.Affixes = new byte[RpcClient.MaxPayloadBytes];
        Check("超大单条拒绝且不堵塞后续写入",
            data.Enqueue(DataChange.ForItem(42, item)) == Ack.Failed && data.Pending == 0);
    }

    private sealed class DelayedPositions : IPositionWriter, IDataWriter
    {
        public readonly TaskCompletionSource<bool> Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<PositionRow> Saved = new();
        private int _fail = 1;
        public int Write(IReadOnlyList<DataChange> batch) => throw new InvalidOperationException();
        public Task<bool> FenceAsync(long pid, long epoch) => Task.FromResult(true);
        public async Task<PositionStatus[]> SaveAsync(PositionRow[] rows)
        {
            if (rows[0].PlayerId == 2 && rows[0].Sequence == 1)
            {
                Held.TrySetResult(true);
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(3));
            }
            if (rows[0].PlayerId == 2 && rows[0].Sequence == RpcSavePosReq.Final &&
                System.Threading.Interlocked.Exchange(ref _fail, 0) == 1)
                throw new TimeoutException("injected position timeout");
            foreach (var row in rows) Saved.Enqueue(row);
            return rows.Select(_ => PositionStatus.Committed).ToArray();
        }
    }

    private static async Task TestPositionQueue()
    {
        var sink = new DelayedPositions();
        using var data = new DataService("", sink);
        data.Start();
        var a = new PositionRow { PlayerId = 2, Epoch = 33, Sequence = 1, MapId = 1, X = 2 };
        var b = a with { PlayerId = 3, Sequence = RpcSavePosReq.Final };
        Check("批次拒绝错分区及重复玩家", !PositionBatch.MatchesLane(0, new[] { a }) &&
            !PositionBatch.MatchesLane(PositionBatch.Lane(2) + 1, new[] { a, a }) &&
            (PositionBatch.Lanes == 1 || !PositionBatch.MatchesLane(PositionBatch.Lane(2) + 1, new[] { a, b })));
        Check("普通位置异步受理", await data.SavePositionAsync(a) == PositionStatus.Accepted);
        await sink.Held.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var after = a with { Sequence = RpcSavePosReq.Final, X = 3 };
        var waiting = data.SavePositionAsync(after);
        var other = data.SavePositionAsync(b);
        if (PositionBatch.Lanes > 1)
            Check("不同位置分区独立刷写", await other == PositionStatus.Committed && !waiting.IsCompleted);
        Check("在途快照拒绝倒序及同版本冲突", await data.SavePositionAsync(a) == PositionStatus.Superseded &&
            await data.SavePositionAsync(after with { X = 4 }) == PositionStatus.Conflict);
        sink.Release.TrySetResult(true);
        Check("写失败重试，旧回包不能清除新位置", await waiting == PositionStatus.Committed &&
            await other == PositionStatus.Committed && sink.Saved.Count == 3 && sink.Saved.Contains(after));
    }

    private static async Task TestWriteBudget()
    {
        const string cs = "Server=localhost;MaximumPoolSize=2;Pooling=true";
        foreach (string mode in new[] { "shared", "quota", "split" })
        {
            var budget = new Mmo.Server.DataHost.WriteBudget(cs, mode, 1);
            using var first = await budget.Critical.EnterAsync(500);
            using var second = await budget.Critical.EnterAsync(25);
            using var position = await budget.Positions.EnterAsync(25);
            Check($"连接总量和位置配额 {mode}", first != null && (second != null) == (mode == "shared") &&
                (position != null) == (mode != "shared") && await budget.Critical.EnterAsync(10) == null);
            first.Dispose();
            using var recovered = await budget.Critical.EnterAsync(50);
            Check($"准入超时后令牌可释放 {mode}", recovered != null);
            if (mode == "split")
            {
                var a = new MySqlConnector.MySqlConnectionStringBuilder(budget.CriticalConnection);
                var p = new MySqlConnector.MySqlConnectionStringBuilder(budget.PositionConnection);
                Check("等额分池各自独立且不扩大配额", a.MaximumPoolSize + p.MaximumPoolSize == 2 &&
                    a.ConnectionString != p.ConnectionString);
            }
        }
    }

    private static void TestAssetCommit()
    {
        TestWriteBudget().GetAwaiter().GetResult();
        TestPositionQueue().GetAwaiter().GetResult();
        var sink = new RecordingWriter();
        using var data = new DataService("", sink);
        var cfg = new ItemConfig { Items = new[] { new ItemDef { Tid = 1, MaxStack = 10 } } }.Build();
        var assets = new AssetService(null, data, cfg);
        var cache = (ConcurrentDictionary<long, PlayerData>)typeof(AssetService)
            .GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(assets);
        var p = cache[42] = new PlayerData { PlayerId = 42, Coin = 100 };
        p.Bag.Capacity = 1;
        p.AddItem(1, 8, cfg, out var first);
        CheckEq("满包部分堆叠失败", ErrorCode.BagFull, assets.ApplyReward(42, -10, 1, 3, "shop", "a"));
        Check("失败不扣款也不改变堆叠", p.Coin == 100 && first.Num == 8 && sink.Attempts == 0);
        CheckEq("余额不足拒绝发货", ErrorCode.NotEnoughCoin, assets.ApplyReward(42, -101, 1, 1, "shop", "b"));
        CheckEq("商城购买", ErrorCode.Ok, assets.ApplyReward(42, -10, 1, 2, "shop", "c"));
        var sale = sink.Batches.Single().Changes;
        Check("同一事务包含实际物品栈、金币和两条流水", sale.Any(c => c.Player?.Coin == 90) &&
            sale.Any(c => c.Item?.Id == first.Id && c.Item.Num == 10) && sale.Count(c => c.Log != null) == 2);
        sink.FailAt = sink.Attempts + 1;
        CheckEq("资产写入异常不返回成功", ErrorCode.SystemErr, assets.AddCoin(42, 1, "test", "d"));
        Check("未确认对象退出缓存", assets.CachedCount == 0 && assets.UrgentFailures == 1);
    }

    private static void TestSceneIsolation()
    {
        using var down = new SceneDownlink();
        var a = down.CreateBuffer();
        var b = down.CreateBuffer();
        a.StageMove(101, 11, 1, 2, 3);
        b.StageMove(202, 22, 3, 4, 5);
        a.StageCombat(101, new CombatEventWire { Kind = 1, Amount = 100 });
        b.StageCombat(202, new CombatEventWire { Kind = 1, Amount = 200 });
        a.FlushStates(20);
        a.FlushCombat();
        Check("A 图只冲刷自己的状态和战斗", down.Stats.Contains("statePkts=1 ") && down.Stats.Contains("combatPkts=1 "));
        b.FlushStates(22);
        b.FlushCombat();
        Check("B 图事件保留到自己的帧", down.Stats.Contains("statePkts=2 ") && down.Stats.Contains("combatPkts=2 "));

        // 未启动网络线程，直接检查下行队列的实际编码内容。
        var queue = (ConcurrentQueue<GatewayPushItem>)typeof(SceneDownlink)
            .GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(down);
        var ticks = queue.Where(x => x.MsgId == Msg.ResEntityStates).ToDictionary(x => x.PlayerId,
            x => RpcCodec.Deserialize<ResEntityStates>(x.Body.AsSpan(0, x.BodyLen).ToArray()).ServerTick);
        Check("各图编码帧号独立", ticks.Count == 2 && ticks[101] == 20 && ticks[202] == 22);

        foreach (int loops in new[] { 1, 2 })
        {
            using var scheduler = new SceneScheduler(loops, 50);
            var one = new SceneService(new WorldScene(1, 1, down));
            var two = new SceneService(new WorldScene(2, 2, down));
            scheduler.Attach(one.Scene);
            scheduler.Attach(two.Scene);
            scheduler.Start();
            var full = new SpatialSnapshot { PlayerId = 1001, AccountId = 10, Level = 1, Hp = 100, MaxHp = 100, MapId = 1 };
            var rejoin = new SpatialSnapshot { PlayerId = 1001, MapId = 1 };
            var original = one.EnterSceneAsync(full).GetAwaiter().GetResult();
            var again = one.EnterSceneAsync(rejoin).GetAwaiter().GetResult();
            var wrong = two.EnterSceneAsync(rejoin).GetAwaiter().GetResult();
            Check($"重连保留 WorldId，looper={loops}", original.Code == 0 && again.Code == 0 &&
                original.WorldId != 0 && again.WorldId == original.WorldId);
            Check($"空快照不能跨图建人，looper={loops}", wrong.Code != 0 && two.Scene.PlayerCount == 0);
        }
        queue.Clear();
    }

    private static void TestTransport()
    {
        Check("单实例心跳未过期", RedisServiceRegistry.TryParseHeartbeat("node|7201|7|115", 114,
            out string host, out int port, out int load) && host == "node" && port == 7201 && load == 7);
        Check("过期实例不能被同服务的其他心跳续期",
            !RedisServiceRegistry.TryParseHeartbeat("node|7201|7|115", 115, out _, out _, out _));
        Check("非法端口不参与路由",
            !RedisServiceRegistry.TryParseHeartbeat("node|70000|0|120", 115, out _, out _, out _));
        var lanes = new OrderedLanes(maxLanes: 1);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();
        lanes.Post(42, async () => { await gate.Task; order.Add(1); });
        bool accepted = lanes.Post(43, () => { order.Add(2); return Task.CompletedTask; });
        lanes.Post(43, () => { order.Add(3); done.SetResult(true); return Task.CompletedTask; });
        gate.SetResult(true);
        Check("车道饱和仍保持顺序", accepted && done.Task.Wait(3000) && order.SequenceEqual(new[] { 1, 2, 3 }));
        var bytes = new byte[] { 0, 1, 2, 3, 4, 5, 6 };
        var parts = new List<ArraySegment<byte>> { new(bytes, 1, 2), new(bytes, 3, 3), new(bytes, 6, 1) };
        SendSegments.Advance(parts, 4);
        Check("短写跨越一帧并停在第二帧中间", parts.Count == 2 && parts[0].Offset == 5 && parts[0].Count == 1);
        SendSegments.Advance(parts, 1);
        Check("短写恰好停在帧边界", parts.Count == 1 && parts[0].Offset == 6);
    }
}
