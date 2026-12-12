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
using Mmo.Server.Data;
using Mmo.Server.Scene;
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
        using var server = new RpcServer("rpc-limit-test", port);
        using var stop = new CancellationTokenSource(5000);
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
