using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Server.Scene;
using Mmo.Server.Global;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Redis;
using Mmo.Shared.Rpc;
using StackExchange.Redis;

namespace Mmo.SelfTest;

internal static partial class Program
{
    private static async Task TestSessionTransfer()
    {
        const long pid = 77;
        var seats = new LineReservations();
        seats.Reserve(pid, 1, 10);
        seats.Reserve(pid, 1, 20);
        seats.Reserve(pid + 1, 2, 20);
        CheckEq("重复申请只预占一个名额", 2, seats.Pending(50));
        seats.Complete(pid + 1, 2, false);
        seats.Complete(pid, 1, true);
        CheckEq("失败立即释放，已入场等待人数报告", 1, seats.Pending(60));
        seats.Report(80);
        CheckEq("人数报告后消除重复统计", 0, seats.Pending(90));
        seats.Reserve(pid, 3, 100);
        seats.Complete(pid, 1, false);
        CheckEq("旧释放不影响新预占", 1, seats.Pending(120));
        CheckEq("无回执时预占自动过期", 0, seats.Pending(100 + LineReservations.LifetimeMs));
        var envelope = new RpcEnvelope { SessionEpoch = 12345678901234567, SceneKey = 17, OneWay = true };
        var restored = RpcCodec.Deserialize<RpcEnvelope>(RpcCodec.Serialize(envelope));
        CheckEq("RPC 保留 64 位会话版本", envelope.SessionEpoch, restored.SessionEpoch);
        using var down = new SceneDownlink();
        var queued = (ConcurrentQueue<GatewayPushItem>)typeof(SceneDownlink)
            .GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(down);
        using (var scheduler = new SceneScheduler(1, 50))
        {
            var world = new WorldScene(3, 1, down) { Capacity = 1 };
            var service = new SceneService(world) { OnRoute = down.SetRoute };
            scheduler.Attach(world);
            scheduler.Start();
            var snapshot = new SpatialSnapshot { PlayerId = pid, AccountId = 10, Level = 1, Hp = 80, MaxHp = 100, MapId = 1 };
            var first = await service.EnterSceneAsync(snapshot, "gw1", 7002, 17, 10);
            service.SetCongestion(pid, 2, 17, 10);
            var full = await service.EnterSceneAsync(new SpatialSnapshot { PlayerId = 78, AccountId = 11,
                Hp = 100, MaxHp = 100, MapId = 1 }, "gw2", 7002, 17, 12);
            CheckEq("地图满员时拒绝新玩家", ErrorCode.SceneFull, full.Code);
            snapshot.Hp = 100;
            var next = await service.EnterSceneAsync(snapshot, "gw2", 7002, 17, 11);
            CheckEq("接管沿用场景当前血量", first.Hp, next.Hp);
            Check("跨网关接管保留原实体", first.Code == 0 && next.Code == 0 &&
                first.WorldId == next.WorldId && world.PlayerCount == 1);
            var packets = queued.Where(x => x.MsgId == Msg.ResEnterAOI).ToArray();
            Check("交接前后的 AOI 分别携带原会话版本", packets.Length == 2 &&
                packets[0].SessionEpoch == 10 && packets[1].SessionEpoch == 11);
            service.LeaveScene(pid, LeaveReason.Disconnect, 17, 10);
            service.LeaveScene(pid, LeaveReason.Disconnect, 17, 0);
            service.SetCongestion(pid, 2, 17, 10);
            var stale = await service.EnterSceneAsync(snapshot, "gw1", 7002, 17, 10);
            Check("旧进图请求不能夺回路由", stale.Code == ErrorCode.AlreadyOnline);
            Check("旧下线和无版本下线均无效", world.PlayerCount == 1);
            CheckEq("新网关不继承旧拥塞状态", (byte)0, down.CongestionLevel(pid));
            var left = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            int attempts = 0;
            world.OnPlayerLeft = (_, _, _, _, epoch) => ++attempts > 1 && left.TrySetResult(epoch);
            service.LeaveScene(pid, LeaveReason.Disconnect, 17, 11);
            CheckEq("离场事件保留被移除实体的版本", 11L, await left.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            CheckEq("离场被拒后重投", 2, attempts);
        }
        queued.Clear();

        // 独立 Redis 可选，默认自测不连接任何外部服务。
        string endpoint = Environment.GetEnvironmentVariable("MMO_SELFTEST_REDIS");
        if (string.IsNullOrEmpty(endpoint)) return;
        using var redis = await ConnectionMultiplexer.ConnectAsync(endpoint);
        var db = redis.GetDatabase();
        string prefix = "mmo:selftest:" + Guid.NewGuid().ToString("N") + ":";
        var store = new PlayerSessions(db, prefix);
        var kicked = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = await store.WatchAsync((id, old) => { if (id == pid) kicked.TrySetResult(old); });
        try
        {
            long one = await store.ClaimAsync(pid);
            Check("首次选角无场景归属", await store.RouteAsync(pid, one) == null);
            var target = new SceneAddress("node", 7202, 17, 1, 1);
            CheckEq("首次分线写入归属", target, await store.RouteAsync(pid, one, target));
            long two = await store.ClaimAsync(pid);
            Check("接管通知只针对旧版本", two > one && await kicked.Task.WaitAsync(TimeSpan.FromSeconds(3)) == one);
            Check("旧网关不能续租，新网关可续租", !await store.RefreshAsync(pid, one) && await store.RefreshAsync(pid, two));
            Check("旧位置与离线请求失效", !await store.IsCurrentAsync(pid, one) &&
                !await store.IsCurrentAsync(pid, 0) && await store.IsCurrentAsync(pid, two));
            using var rpc = new RpcServer("session-test", 0, store);
            int executions = 0;
            rpc.Register(RpcMethod.EquipStrengthen, _ => { executions++; return new RpcEnvelope(); });
            var handler = typeof(RpcServer).GetMethod("HandleAsync", PrivateInstance);
            Task<RpcEnvelope> Run(long epoch, long account) => (Task<RpcEnvelope>)handler.Invoke(rpc,
                new object[] { new RpcEnvelope { Method = (int)RpcMethod.EquipStrengthen, SessionEpoch = epoch,
                    OpId = RpcCodec.MakeOpId(pid, account, "epoch") } });
            Check("接管后旧网关和无版本写入不可执行", (await Run(one, 9)).Code == ErrorCode.AlreadyOnline
                && (await Run(0, 9)).Code == ErrorCode.AlreadyOnline && executions == 0);
            Check("当前版本和已受理内部命令正常执行", (await Run(two, 9)).Code == 0 &&
                (await Run(0, 0)).Code == 0 && executions == 2);
            Check("旧场景不能删除接管后的线路", !await store.ReleaseRouteAsync(pid, one));
            CheckEq("跨网关重登复用原线", target, await store.RouteAsync(pid, two, target with { SceneKey = 18 }));
            bool refused = false;
            try { await store.RouteAsync(pid, one, target); }
            catch (InvalidOperationException) { refused = true; }
            Check("过期选角无法重新占线", refused);
            Check("正常离场释放线路", await store.ReleaseRouteAsync(pid, two) && await store.RouteAsync(pid, two) == null);
            await store.CloseRouteAsync(pid, two);
            bool closed = false;
            try { await store.RouteAsync(pid, two, target); }
            catch (InvalidOperationException) { closed = true; }
            Check("离场已提交的会话不能再进图", closed);
            long[] claims = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => store.ClaimAsync(pid)));
            Check("并发接管仅最高版本有效", claims.Distinct().Count() == claims.Length &&
                (await Task.WhenAll(claims.Select(e => store.IsCurrentAsync(pid, e)))).Count(ok => ok) == 1 &&
                await store.IsCurrentAsync(pid, claims.Max()));
            await db.KeyDeleteAsync(prefix + "epoch");
            long reseeded = await store.ClaimAsync(pid);
            Check("丢失自增键后仍超过现有玩家版本", reseeded > claims.Max());
            await db.KeyDeleteAsync(new RedisKey[] { prefix + "owner:" + pid, prefix + "epoch" });
            await Task.Delay(25);
            long restarted = await store.ClaimAsync(pid);
            Check("空 Redis 恢复后新会话不复用首次版本", restarted > reseeded &&
                !await store.IsCurrentAsync(pid, one) && await store.IsCurrentAsync(pid, restarted));
        }
        finally
        {
            await watch.UnsubscribeAsync();
            await db.KeyDeleteAsync(new RedisKey[] { prefix + "owner:" + pid, prefix + "epoch" });
        }
    }
}
