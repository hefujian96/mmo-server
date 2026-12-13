using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Mmo.Server.Gateway;
using Mmo.Server.Gateway.Net;
using Mmo.Server.Gateway.Rpc;
using Mmo.Server.Scene;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.SelfTest;

internal static partial class Program
{
    private static void TestDownlinkProtection()
    {
        TestGatewaySendWorkers();
        var pushClients = Enumerable.Range(0, 4).Select(i => RpcClient.ForPushShard("127.0.0.1", 19100, i)).ToArray();
        Check("同网关四片独立连接且同片复用", pushClients.Distinct().Count() == 4 &&
            pushClients.Select((client, i) => client == RpcClient.ForPushShard("127.0.0.1", 19100, i)).All(b => b) &&
            !pushClients.Contains(RpcClient.ForEndpoint("gatewayrpc", "127.0.0.1", 19100)));
        bool tooMany = false;
        try { RpcClient.ForPushShard("127.0.0.1", 19100, 4); }
        catch (ArgumentOutOfRangeException) { tooMany = true; }
        Check("拒绝创建第五条分片连接", tooMany);
        static GatewayPushItem Item(uint msg, byte seq) => new()
        {
            PlayerId = 4, SessionEpoch = 10, MsgId = msg, Body = new[] { seq }
        };
        static SceneDownlink.ShardBucket Shard(params GatewayPushItem[] items)
        {
            var shard = new SceneDownlink.ShardBucket();
            shard.Items.AddRange(items);
            shard.Bytes = items.Sum(i => PushBatchBudget.ItemBytes(i.Body.Length));
            return shard;
        }

        TestSceneRespawn();
        var slot = typeof(Mmo.Core.Actor.SceneScheduler).GetMethod("NextSlot", BindingFlags.Static | BindingFlags.NonPublic);
        long Next(int phase, long now) => (long)slot.Invoke(null, new object[] { 100L, phase, 50, now });
        Check("错峰按绝对时间对齐，按时到达不另等一帧，迟到后恢复相位",
            Next(12, 101) == 112 && Next(12, 112) == 112 && Next(12, 114) == 162 && Next(37, 530) == 537);

        Check("本机下行计时允许毫秒字段回绕", DownlinkProbe.Elapsed(65534, 3) == 5);
        var marked = Item(Msg.ResCast, 1);
        marked.ProbeStamp = 65536;
        Check("探针计时在推送协议中往返", RpcCodec.Deserialize<GatewayPushBatch>(RpcCodec.Serialize(
            new GatewayPushBatch { Items = new[] { marked } })).Items[0].ProbeStamp == 65536);

        using (var stopped = new SceneDownlink())
        {
            stopped.SetRoute(4, "127.0.0.1", 1, 10);
            Check("停推拒绝未指定代次和过期代次", !stopped.StopPush(4, 0) && !stopped.StopPush(4, 9));
            stopped.Send(4, Msg.ResMoveTo, new ResMoveTo { X = 1 });
            Check("停推提示只对匹配路由生效且可重复", stopped.StopPush(4, 10) && stopped.StopPush(4, 10));
            stopped.Send(4, Msg.ResMoveTo, new ResMoveTo { X = 2 });
            stopped.Broadcast(new long[] {4}, Msg.ResMoveTo, new ResMoveTo { X = 3 });
            Check("停推前已接纳仍待结算，停推后不入队", stopped.Stats.Contains("pending=1 ") &&
                stopped.Stats.Contains("stoppedRoutes=1 offlineSkipped=2 "));
            stopped.SetRoute(4, "127.0.0.1", 1, 11);
            stopped.Send(4, Msg.ResMoveTo, new ResMoveTo { X = 4 });
            Check("重登路由独立恢复，旧停推不能影响新代次",
                !stopped.StopPush(4, 10) && stopped.Stats.Contains("pending=2 "));
            stopped.StopPush(4, 11);
            stopped.Dispose();
            Check("已受理的过期消息保留丢弃计数", stopped.Stats.Contains("pending=0 ")
                && stopped.Stats.Contains("stale=2 ") && stopped.Stats.Contains("dropped=2 "));
        }

        using (var aged = new SceneDownlink())
        {
            var oldState = Item(Msg.ResEntityStates, 1);
            oldState.EnqueuedMs = 800;
            oldState.Owned = true;
            var keep = Item(Msg.ResEntityEnter, 2);
            keep.EnqueuedMs = 800;
            var fresh = Item(Msg.ResMoveTo, 3);
            fresh.EnqueuedMs = 999;
            var batch = new GatewayPushBatch { Items = new[] { oldState, keep, fresh } };
            typeof(SceneDownlink).GetField("_pending", PrivateInstance).SetValue(aged, 3L);
            aged.ExpireStates(new SceneDownlink.SendQueue(0), batch, 1000);
            Check("时效开关关闭不影响旧状态", batch.Items.Length == 3);
            var timed = new SceneDownlink.SendQueue(200);
            aged.ExpireStates(timed, batch, 1000);
            Check("达到年龄阈值只清理可丢状态，保序且只归还一次",
                timed.Expired == 1 && batch.Items.SequenceEqual(new[] {keep, fresh}) &&
                aged.Stats.Contains("pending=2 ") && aged.Stats.Contains("pooled=1 "));
        }

        using (var pressure = new SceneDownlink())
        {
            var pending = typeof(SceneDownlink).GetField("_pending", PrivateInstance);
            pending.SetValue(pressure, (long)PushQueuePolicy.HighWatermark - 1);
            Parallel.For(0, 32, i => pressure.Send(4, Msg.ResMoveTo, new ResMoveTo { X = i + 1 }));
            Check("一级水位原子占位，竞争最后一个位置只允许一个生产者",
                (long)pending.GetValue(pressure) == PushQueuePolicy.HighWatermark &&
                pressure.Stats.Contains("qDrop=31 "));
            pending.SetValue(pressure, (long)PushQueuePolicy.CriticalWatermark);
            pressure.Send(4, Msg.ResCast, new ResCast());
            Check("关键水位拒绝单独记账", pressure.Stats.Contains("qCritical=1 ") &&
                pressure.Stats.Contains("criticalDrop=1 "));
            // 测试模拟的积压没有实际条目，恢复为仅剩的一条，并在排空前切换代次。
            pending.SetValue(pressure, 1L);
            pressure.SetRoute(4, "127.0.0.1", 1, 11);
            pressure.Dispose();
            Check("关闭时过期路由结算一次且清空字节", pressure.Stats.Contains("pending=0 queuedKB=0 sendQ=0 ") &&
                pressure.Stats.Contains("stale=1 ") && pressure.Stats.Contains("dropped=33 ") &&
                (long)typeof(SceneDownlink).GetField("_queuedBytes", PrivateInstance).GetValue(pressure) == 0);
        }

        Check("单个和批量 AOI 进出都不能作为状态丢弃",
            new[] { Msg.ResEntityEnter, Msg.ResEntityLeave, Msg.ResEnterAOI, Msg.ResLeaveAOI }
                .All(id => !Msg.IsDiscardableDownlink(id)));
        using (var receipts = new SceneDownlink())
        {
            var items = new[] { Item(Msg.ResEntityStates, 1) };
            receipts.ApplyReceipt(items, new RpcEnvelope { Code = 504 }, false);
            receipts.ApplyReceipt(items, new RpcEnvelope { Code = 504 }, true);
            receipts.ApplyReceipt(items, new RpcEnvelope { PushRejected = 2 }, true);
            Check("写前超时明确失败，写后超时或回执损坏按未知处理",
                receipts.Stats.Contains("rpcFailed=1 rpcUnknown=2 ") && receipts.Stats.Contains("dropped=3 "));
        }

        using var down = new SceneDownlink();
        var q = new SceneDownlink.SendQueue();
        var states = new List<GatewayPushItem> { Item(Msg.ResEntityStates, 0) };
        bool all = true;
        for (int i = 0; i < SceneDownlink.SendQueue.NormalLimit; i++)
            all &= q.Offer(states, PushBatchBudget.ItemBytes(1), false, out _);
        Check("分片为必要事件留出八个批次", all && q.UnderPressure && !q.Offer(states, 45, false, out _));
        var owned = Item(Msg.ResMoveTo, 1);
        owned.Owned = true;
        // 模拟已经通过一级准入的四个条目。
        typeof(SceneDownlink).GetField("_pending", PrivateInstance).SetValue(down, 4L);
        down.OfferBatch(q, Shard(owned, Item(Msg.ResCast, 2), Item(Msg.ResEntityStates, 3)));
        down.OfferBatch(q, Shard(Item(Msg.ResLeaveAOI, 4)));
        Check("压力下仅过滤可丢消息并归还唯一持有的包体",
            q.Trimmed == 2 && down.Stats.Contains("pooled=1 ") && down.Stats.Contains("pending=2 "));
        for (int i = 0; i < SceneDownlink.SendQueue.NormalLimit; i++)
            all &= q.Take(false)?.Materialize().Items[0].Body[0] == 0;
        var tail = q.Take(false).Materialize().Items;
        Check("预留区只追加 FIFO 尾部，不绕过前序事件",
            all && tail.Select(x => x.Body[0]).SequenceEqual(new byte[] { 2, 4 }) && q.Take(false) == null);
        var full = new SceneDownlink.SendQueue();
        for (int i = 0; i < PushQueuePolicy.SenderQueueBatches; i++)
            all &= full.Offer(states, PushBatchBudget.MaxBatchBytes, true, out _);
        down.OfferBatch(full, Shard(Item(Msg.ResCast, 5)));
        Check("分片满时关键损失计入全链路指标",
            all && full.Refused == 1 && down.Stats.Contains("criticalDrop=1 ") && down.Stats.Contains("sqRejected=1 "));
        q.Complete();
        Check("完成后退出并拒绝追加", q.Take(true) == null && !q.Offer(states, 45, true, out _));

        var ackBatch = new GatewayPushBatch { Items = new[] {
            Item(Msg.ResCast, 1), Item(Msg.ResCast, 2), Item(Msg.ResMoveTo, 3), Item(Msg.ResCast, 4)
        }};
        int deliveries = 0, recovery = 0;
        using var server = new GatewayPushServer(0, (_, _, body, _, _) =>
        {
            deliveries++;
            return body[0] switch
            {
                1 => PushResult.Accepted, 2 => PushResult.Stale, 3 => PushResult.Rejected,
                _ => throw new InvalidOperationException("test delivery failure")
            };
        }, requestResync: (_, _) => recovery++);
        var method = typeof(GatewayPushServer).GetMethod("HandlePush", PrivateInstance);
        RpcEnvelope Deliver(int lane) => (RpcEnvelope)method.Invoke(server, new object[]
        {
            new RpcEnvelope { PushLane = lane, Payload = RpcCodec.Serialize(ackBatch) }
        });
        Check("错分片整批拒绝，不能出现部分写入", Deliver(2).Code == 400 && deliveries == 0);
        var ack = RpcCodec.Deserialize<RpcEnvelope>(RpcCodec.Serialize(Deliver(1)));
        Check("网关反馈过期、拒绝和异常，不对过期代次请求恢复",
            ack.Code == 0 && ack.PushStale == 1 && ack.PushRejected == 2 && ack.PushFaults == 1
            && ack.PushCritical == 1 && recovery == 1 && deliveries == 4);
        var old = RpcCodec.Deserialize<RpcEnvelope>(RpcCodec.Serialize(new RpcEnvelope { Method = (int)RpcMethod.GatewayPush }));
        Check("旧协议未指定片号保持兼容", old.PushLane == 0 && Deliver(0).Code == 0);
        var gateway = new GatewayService(0, null, null, null);
        gateway.Stop();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndpoint);
        using var socket = listener.AcceptSocket();
        var conn = new TcpConnection(socket);
        var session = gateway.Sessions.OnConnected(conn);
        gateway.Sessions.BindPlayer(session, 4, 11);
        gateway.ResyncIfCurrent(4, 10);
        Check("旧代次恢复指令和推送均不能作用于新连接", !conn.IsClosed &&
            gateway.TryPushRaw(4, Msg.ResCast, new byte[1], 1, 10) == PushResult.Stale);
        static long Refused(string key) => long.Parse(GatewayService.PushRefusalStats.Split(' ')
            .Single(x => x.StartsWith(key + "=")).Split('=')[1]);
        long invalidBefore = Refused("pushInvalid"), fullBefore = Refused("pushEntryLimit");
        session.Entering = true;
        session.EnterBufferBytes = Mmo.Server.Gateway.Sessions.Session.EnterBufferLimit;
        Check("区分非法长度、进图缓冲满与旧会话",
            gateway.TryPushRaw(4, Msg.ResCast, new byte[1], 2, 11) == PushResult.Rejected &&
            gateway.TryPushRaw(4, Msg.ResCast, new byte[1], 1, 11) == PushResult.Rejected &&
            gateway.TryPushRaw(4, Msg.ResCast, new byte[1], 1, 10) == PushResult.Stale &&
            Refused("pushInvalid") == invalidBefore + 1 && Refused("pushEntryLimit") == fullBefore + 1);
        session.Entering = false;
        session.EnterBufferBytes = 0;
        Check("拒绝超过实际缓冲的 TCP 帧", !conn.Send(new byte[1], 2) && !conn.SendCritical(new byte[1], 2));
        Check("普通帧、同序场景事件和控制帧均可排队",
            conn.Send(new byte[10]) && conn.SendCritical(new byte[13], ordered: true) && conn.SendCritical(new byte[15]));
        int closeCount = 0;
        conn.OnClosed = _ => Interlocked.Increment(ref closeCount);
        gateway.ResyncIfCurrent(4, 11);
        conn.Close();
        Check("重复关闭只通知一次", closeCount == 1);
        Check("关闭时归还普通帧和两类关键帧配额",
            (int)typeof(TcpConnection).GetField("_pendingSends", PrivateInstance).GetValue(conn) == 0 &&
            (long)typeof(TcpConnection).GetField("_pendingCriticalBytes", PrivateInstance).GetValue(conn) == 0);
        Check("必要事件不可恢复时仅关闭匹配连接", conn.IsClosed);
    }

    private static void TestGatewaySendWorkers()
    {
        using var workers = new SocketSendWorkers(1);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var slowClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        slowClient.ReceiveBufferSize = 1024;
        slowClient.Connect(listener.LocalEndpoint);
        using var slowSocket = listener.AcceptSocket();
        slowSocket.SendBufferSize = 1024;
        var slow = new TcpConnection(slowSocket, workers);
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        client.Connect(listener.LocalEndpoint);
        using var socket = listener.AcceptSocket();
        using var input = new NetworkStream(client) { ReadTimeout = 3000 };
        var fast = new TcpConnection(socket, workers);
        bool Empty(TcpConnection c) =>
            (int)typeof(TcpConnection).GetField("_pendingSends", PrivateInstance).GetValue(c) == 0 &&
            (long)typeof(TcpConnection).GetField("_pendingCriticalBytes", PrivateInstance).GetValue(c) == 0;
        try
        {
            // 不读慢连接，使它停在异步写上。另一个连接必须仍可由同一线程连续服务。
            var large = new byte[16384];
            for (int i = 0; i < 96; i++) slow.Send(large);
            slow.Start();
            for (int i = 0; i < 192; i++)
            {
                if ((i & 1) == 0) fast.Send(new[] { (byte)i });
                else fast.SendCritical(new[] { (byte)i }, ordered: true);
            }
            fast.SendCritical(new byte[] { 255 });
            fast.Start();
            byte[] received = new byte[193];
            input.ReadExactly(received);
            Check("同线程慢连接不阻塞正常连接，控制帧优先，场景帧跨批有序",
                received[0] == 255 && received.Skip(1).SequenceEqual(Enumerable.Range(0, 192).Select(i => (byte)i)));
            // 关闭调度器与在线连接并发时，后续唤醒必须可靠交给线程池。
            workers.Dispose();
            fast.SendCritical(new byte[] { 199 }, ordered: true);
            Check("发送线程停止后连接仍可排空", input.ReadByte() == 199 &&
                SpinWait.SpinUntil(() => Empty(fast), 2000) && fast.DroppedFrames == 0);
        }
        finally
        {
            fast.Close();
            slow.Close();
        }
        Check("关闭慢连接后释放未发送和在途帧配额", SpinWait.SpinUntil(() => Empty(slow), 2000));
    }
}
