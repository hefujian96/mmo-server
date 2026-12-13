using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Core.Timing;
using Mmo.Game.Items;
using Mmo.Server.Data;
using Mmo.Server.Scene;
using Mmo.Server.Gateway.Sessions;
using Mmo.Shared.Common;
using Mmo.Shared.Concurrency;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.SelfTest;

internal static partial class Program
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static async Task TestRpcLimits()
    {
        var player = new PlayerData { Coin = 100 };
        static long AllocatedPerClone(PlayerData original, bool scalar)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 64; i++)
                GC.KeepAlive(scalar ? original.CloneForScalarChange() : original.CloneForAssets());
            return (GC.GetAllocatedBytesForCurrentThread() - start) / 64;
        }
        _ = player.CloneForAssets();
        _ = player.CloneForScalarChange();
        long emptyFullCopy = AllocatedPerClone(player, false), emptyScalar = AllocatedPerClone(player, true);
        for (int i = 1; i <= player.Bag.Capacity; i++)
            player.Bag.Restore(new ItemInstance { Id = i, Tid = 5004, Num = 1 });
        long fullCopy = AllocatedPerClone(player, false), fullScalar = AllocatedPerClone(player, true);
        Console.WriteLine($"[alloc] bytes/clone empty={emptyFullCopy}/{emptyScalar} full={fullCopy}/{fullScalar}");
        var change = player.CloneForScalarChange();
        change.Coin -= 50;
        var inventory = player.CloneForAssets();
        inventory.Bag.Get(1).Num++;
        Check("满包标量草稿分配下降，金币和物品草稿不污染原值", fullCopy > 10 * fullScalar &&
            emptyFullCopy > emptyScalar && player.Coin == 100 && player.Bag.Get(1).Num == 1);
        var window = new Mmo.Core.Diagnostics.FrameWindow();
        for (int i = 1; i <= 100; i++)
            window.Observe(TimeSpan.FromMilliseconds(i <= 95 ? 50 : 51), i, 1024);
        string line = window.ReadAndReset(out bool slow);
        Check("慢帧比例达到百分之五报告过载", slow);
        Check("帧分位区分 50ms 边界且窗口不累计", line.Contains("frames=100 p95ms=50 p99ms=51 over50=5") &&
            line.Contains("inboxMax=100 bytesPerFrame=1024") && window.ReadAndReset() == "frames=0");
        window.Observe(TimeSpan.Zero, SceneActor.InboxCapacity * 3 / 4, 0);
        window.ReadAndReset(out bool queued);
        window.ReadAndReset(out bool cleared);
        Check("积压达到四分之三告警，空窗口清除", queued && !cleared);
        var stats = new PerfStats.Series();
        Parallel.For(0, 100, i =>
        {
            stats.Observe(PerfStats.Stage.Queue, 0, i < 95 ? 0 : System.Diagnostics.Stopwatch.Frequency / 1000);
            stats.Finish(i == 1 ? 503 : i == 2 ? 504 : 0);
        });
        var report = stats.Snapshot();
        Check("并发统计分位与超时拒绝互斥", report.Contains("n=100 timeout=1 reject=1 failed=0") &&
            report.Contains("Queue[100]=1/1/1024"));
        var business = new BusinessLane();
        var shop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<int>();
        business.TryPost(async () => { await shop.Task; seen.Add(1); });
        business.TryPost(() => { seen.Add(2); return Task.CompletedTask; });
        for (int i = 2; i < BusinessLane.Limit; i++) business.TryPost(() => Task.CompletedTask);
        Check("慢商城期间战斗输入不等待业务，切图需要屏障", !business.Barrier.IsCompleted &&
            BusinessLane.IsRealtime(Msg.ReqCast) && BusinessLane.IsRealtime(Msg.ReqMoveTo) &&
            !BusinessLane.IsRealtime(Msg.ReqEnterScene) && !business.TryPost(() => Task.CompletedTask));
        shop.SetResult(true);
        await business.Barrier.WaitAsync(TimeSpan.FromSeconds(2));
        Check("普通业务串行并释放容量", seen.SequenceEqual(new[] { 1, 2 }) && business.Pending == 0);
        var mailbox = new SessionMailbox();
        Check("邮箱限制字节且取出后释放", mailbox.Post(1, null, 512 * 1024) && !mailbox.Post(2, null, 1)
            && mailbox.TryDequeue(out _, out _) && mailbox.QueuedBytes == 0);

        var lanes = new OrderedLanes(perLane: 1, total: 2, controlReserve: 1, byteLimit: 8);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();
        Check("普通车道接收首个请求", lanes.Post(7, async () => { await release.Task; order.Add(1); }, 8));
        Check("同车道、全局字节超限均拒绝", !lanes.Post(7, () => Task.CompletedTask) &&
            !lanes.Post(8, () => Task.CompletedTask, 1));
        Check("预留控制容量仍按先后执行", lanes.Post(7, () => { order.Add(2); return Task.CompletedTask; }, 1, true)
            && !lanes.Post(7, () => Task.CompletedTask, 1, true));
        release.SetResult(true);
        Check("任务结束释放计数和字节", SpinWait.SpinUntil(() => lanes.Outstanding == 0, 2000)
            && lanes.Rejected == 3 && order.SequenceEqual(new[] { 1, 2 }) && lanes.Post(7, () => Task.CompletedTask, 8));

        // 仅绑定回环，直接驱动实际 ServeAsync，绕开服务注册和线上 Redis。
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var client = RpcClient.ForEndpoint("rpc-limit-test", "127.0.0.1", port);
        using var server = new RpcServer("rpc-limit-test", port) { SplitPlayerLists = true };
        using var stop = new CancellationTokenSource(5000);
        var listGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int listCalls = 0;
        server.Register(RpcMethod.PlayerList, async env =>
        {
            if (RpcCodec.AccOf(env.OpId) == 101 && Interlocked.Increment(ref listCalls) == 1)
            {
                listEntered.TrySetResult(true);
                await listGate.Task.WaitAsync(stop.Token);
            }
            return new RpcEnvelope { Code = 0 };
        });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        server.Register(RpcMethod.Backpack, async env =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult(true);
                await gate.Task.WaitAsync(stop.Token);
            }
            return new RpcEnvelope { Code = 0 };
        });
        string op = RpcCodec.MakeOpId(92, 0, "queue");
        Task<RpcEnvelope> Call(int ms) => client.CallAsync(RpcMethod.Backpack, new ReqPullBackpack(), ms, opId: op);
        var first = Call(3000);
        var socket = await listener.AcceptSocketAsync(stop.Token);
        var serving = (Task)typeof(RpcServer).GetMethod("ServeAsync", PrivateInstance)
            .Invoke(server, new object[] { socket, stop.Token });
        await entered.Task.WaitAsync(stop.Token);
        var waiting = Enumerable.Range(0, 8).Select(_ => Call(150)).ToArray();
        var other = await client.CallAsync(RpcMethod.Backpack, new ReqPullBackpack(), 1500,
            opId: RpcCodec.MakeOpId(93, 0, "other"));
        Check("慢玩家不阻塞另一车道", other.Code == 0 && !first.IsCompleted);
        Check("同连接等待超时释放在途名额", (await Task.WhenAll(waiting)).All(r => r.Code == 504)
            && client.InFlight == 1 && !listener.Pending());
        await Task.Delay(100);
        gate.SetResult(true);
        Check("过期排队命令不会执行，后续请求正常", (await first).Code == 0 &&
            (await Call(1500)).Code == 0 && calls == 3 && client.InFlight == 0);
        Task<RpcEnvelope> ListPlayers(long acc, string trace) =>
            client.CallAsync(RpcMethod.PlayerList, new ReqPlayerList(), 2000, idempotent: true,
                opId: RpcCodec.MakeOpId(0, acc, trace));
        var creating = ListPlayers(101, "create");
        await listEntered.Task.WaitAsync(stop.Token);
        var same = ListPlayers(101, "retry");
        var sameLane = ListPlayers(105, "same-lane");
        var different = await ListPlayers(102, "other-lane");
        Check("首角创建等待时其他账号分片可返回", different.Code == 0 && !creating.IsCompleted);
        Check("同账号及同分片查询保持串行", listCalls == 1 && !same.IsCompleted && !sameLane.IsCompleted);
        listGate.SetResult(true);
        Check("首角创建结束后排队请求均可返回",
            (await Task.WhenAll(creating, same, sameLane)).All(r => r.Code == 0) && listCalls == 2);
        client.Dispose();
        await serving.WaitAsync(stop.Token);
    }

    private static void TestPickupConfirmation()
    {
        using var down = new SceneDownlink();
        var world = new WorldScene(3, 1, down);
        var service = new SceneService(world) { OnRoute = down.SetRoute };
        var queued = (ConcurrentQueue<GatewayPushItem>)typeof(SceneDownlink).GetField("_queue", PrivateInstance).GetValue(down);
        void Pump() => typeof(SceneActor).GetMethod("Pump", PrivateInstance).Invoke(world, null);
        void Invoke(string method, params object[] args) => typeof(WorldScene).GetMethod(method, PrivateInstance).Invoke(world, args);
        void Enter(long epoch)
        {
            var enter = service.EnterSceneAsync(new SpatialSnapshot { PlayerId = 9, AccountId = 1,
                Hp = 100, MaxHp = 100, Level = 1, MapId = 1 }, "gw", 7002, 17, epoch);
            Pump();
            CheckEq("拾取测试进图", 0, enter.GetAwaiter().GetResult().Code);
        }
        long Spawn()
        {
            long id = (long)typeof(WorldScene).GetField("_nextWorldId", PrivateInstance).GetValue(world);
            Invoke("SpawnDrop", 5004, 2, 0f, 0f, 9L);
            return id;
        }
        void Pickup(long id) { service.Pickup(9, id, 17, 10); Pump(); }
        ResPickup Last()
        {
            var x = queued.Last(it => it.MsgId == Msg.ResPickup);
            return RpcCodec.Deserialize<ResPickup>(x.Body.AsSpan(0, x.BodyLen).ToArray());
        }
        Enter(10);
        var players = (Dictionary<long, Mmo.Game.Players.PlayerEntity>)typeof(WorldScene)
            .GetField("_players", PrivateInstance).GetValue(world);
        var player = players[9];
        var expOrders = new List<ExperienceOrder>();
        world.BeginExperience = order =>
        {
            expOrders.Add(order);
            return Task.FromResult(expOrders.Count == 1 ? null :
                new RpcProgressResult { Level = 2, Exp = expOrders.Count == 2 ? 2 : 9 });
        };
        Invoke("GrantExp", player, 152);
        Invoke("ResolveExperience", 0L);
        Invoke("GrantExp", player, 7);
        Check("回包未知时不提前升级", player.Level == 1 && world.PendingExperienceCount == 1);
        Invoke("ResolveExperience", 300L);
        Invoke("ResolveExperience", 301L);
        Check("击杀重试使用原金额，新增经验另行提交", expOrders.Count == 3 && expOrders[1].Retry
            && expOrders[0].CommandId == expOrders[1].CommandId && expOrders[1].Exp == 152
            && expOrders[2].Exp == 7 && expOrders[2].CommandId != expOrders[1].CommandId
            && player.Level == 2 && player.Exp == 9 && world.PendingExperienceCount == 0);

        long id = Spawn();
        Pickup(id);
        Check("出口满时保留掉落", Last().Code == ErrorCode.RateLimited && world.DropCount == 1 && world.PendingPickupCount == 0);
        var orders = new List<PickupOrder>();
        var pending = new TaskCompletionSource<PickupOutcome?>();
        world.BeginPickup = order => { orders.Add(order); return pending.Task; };
        Pickup(id);
        Pickup(id);
        Check("同一掉落待确认时只发一单", Last().Code == ErrorCode.InvalidState && orders.Count == 1 && world.DropCount == 1);
        long now = FrameClock.NowMs;
        pending.SetResult(new PickupOutcome(ErrorCode.BagFull, 0));
        Invoke("ResolvePickups", now);
        Check("背包满释放占用", Last().Code == ErrorCode.BagFull && world.DropCount == 1 && world.PendingPickupCount == 0);
        pending = new TaskCompletionSource<PickupOutcome?>();
        Pickup(id);
        pending.SetResult(null);
        Invoke("ResolvePickups", now);
        Invoke("UpdateDrops", now + 30000);
        Check("回包丢失时过期扫描不删除待确认掉落", world.DropCount == 1 && world.PendingPickupCount == 1);
        pending = new TaskCompletionSource<PickupOutcome?>();
        pending.SetResult(new PickupOutcome(0, 9981));
        Invoke("ResolvePickups", now + 30100);
        Check("拒绝后新建单号，超时查询沿用原单", orders.Count == 3 && orders[0].CommandId != orders[1].CommandId
            && orders[1].CommandId == orders[2].CommandId && orders[2].Retry);
        Check("实际入包实例号确认后才移除掉落", world.DropCount == 0 && Last().Code == 0 && Last().InstanceId == 9981);
        int before = queued.Count(it => it.MsgId == Msg.ResPickup);
        Pickup(Spawn());
        Enter(11);
        Invoke("ResolvePickups", now + 30200);
        Check("接管后旧拾取结果只结算不发给新会话", world.DropCount == 0 && queued.Count(it => it.MsgId == Msg.ResPickup) == before);

        int saves = 0;
        world.OnPlayerLeft = (_, _, _, _, _) => ++saves > 1;
        pending = new TaskCompletionSource<PickupOutcome?>();
        service.Pickup(9, Spawn(), 17, 11);
        Pump();
        var drained = world.BeginDrain();
        world.Tick(now + 30300);
        Check("封闭地图邮箱时施法和拾取均显式拒绝", !service.TryCast(9, 1, 2, 17, 11) &&
            !service.TryPickup(9, 1, 17, 11));
        Check("停服封闭入口但等待在途回执", !world.Post(new SceneMessage(SceneMsgKind.Touch, 9, null, 11)) &&
            !drained.IsCompleted && saves == 0);
        pending.SetResult(new PickupOutcome(0, 789));
        world.Tick(now + 30400);
        Check("最后保存位置出口满时不提前宣布完成", world.DropCount == 0 && !drained.IsCompleted && saves == 1);
        world.Tick(now + 30500);
        Check("停服处理完成后才释放帧循环", drained.IsCompleted && saves == 2);
    }
    private static void TestVersionedProgress()
    {
        long a = VersionClock.Next(), b = VersionClock.Next(), c = VersionClock.Next();
        Check("版本时钟严格递增", b > a && c > b);

        var p1 = DataChange.ForProgress(42, 10, 1000);
        var p2 = DataChange.ForProgress(42, 11, 2000);
        Check("进度变更带版本且递增", p1.Version > 0 && p2.Version > p1.Version);

        var pos1 = DataChange.ForPosition(42, 1, 1, 2);
        var pos2 = DataChange.ForPosition(42, 1, 3, 4);
        Check("位置变更带版本且递增", pos1.Version > 0 && pos2.Version > pos1.Version);

        // 线格式往返必须保留版本（RemoteDataWriter / DataHost 路径）
        var wire = DataWireConvert.ToWire(p2);
        var back = DataWireConvert.FromWire(wire);
        Check("线格式保留进度版本", wire.Version == p2.Version && back.Version == p2.Version);

        var pwire = DataWireConvert.ToWire(pos2);
        var pback = DataWireConvert.FromWire(pwire);
        Check("线格式保留位置版本", pwire.Version == pos2.Version && pback.Version == pos2.Version);
    }
}
