using System;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Gateway.Rpc;

public enum PushResult { Accepted, Stale, Rejected }

/// <summary>
/// 网关的 **RPC 服务端**：只做一件事——接收场景推来的批量数据包，写回客户端连接。
/// <para>
/// 为什么单独开一个端口而不是复用 7001：
/// 7001 是**客户端协议**（16 字节帧头 + 游戏消息），
/// 这里是**内部 RPC**（RpcEnvelope）。两者混在一起会让协议层互相污染。
/// </para>
/// </summary>
public sealed class GatewayPushServer : IDisposable
{
    private readonly RpcServer _server;
    private readonly Func<GatewayPushItem, PushResult> _deliver;
    private readonly Action<long, long> _resync;
    private long _stale, _critical;

    private long _batches;
    private long _items;
    private long _missed;
    private long _emptyBatches;

    // 诊断：拆开"反序列化"和"逐条投递"的耗时
    private long _deserTicks;
    private long _deliverTicks;
    private long _deliverMaxTicks;
    private long _bytes;
    private long _maxBytes;

    public GatewayPushServer(int port, Action<long, uint, byte[], int, long> deliver, Action<ChatBroadcastEvt> onChatBroadcast = null,
        Action<long, long> requestResync = null)
        : this(port, (pid, msg, bytes, len, epoch) =>
          {
              deliver(pid, msg, bytes, len, epoch);
              return PushResult.Accepted;
          }, onChatBroadcast, requestResync) { }

    public GatewayPushServer(int port, Func<long, uint, byte[], int, long, PushResult> deliver,
        Action<ChatBroadcastEvt> onChatBroadcast = null, Action<long, long> requestResync = null)
        : this(port, it => deliver(it.PlayerId, it.MsgId, it.Body, it.BodyLen, it.SessionEpoch),
            onChatBroadcast, requestResync) { }

    public GatewayPushServer(int port, Func<GatewayPushItem, PushResult> deliver,
        Action<ChatBroadcastEvt> onChatBroadcast = null, Action<long, long> requestResync = null)
    {
        _resync = requestResync;
        _deliver = deliver;
        _server = new RpcServer("gatewayrpc", port);
        _server.Register(RpcMethod.GatewayPush, HandlePush);
        if (requestResync != null)
            _server.Register(RpcMethod.GatewayResync, env =>
            {
                var items = RpcCodec.Deserialize<GatewayPushBatch>(env.Payload).Items;
                if (items == null || items.Length > 128) return new RpcEnvelope { Code = 400 };
                foreach (var item in items)
                    if (item.PlayerId > 0 && item.SessionEpoch > 0) requestResync(item.PlayerId, item.SessionEpoch);
                return new RpcEnvelope();
            });

        // 聊天频道事件：世界/场景**不逐人推**，Chat 只发一条，由网关本地过滤广播。
        if (onChatBroadcast != null)
        {
            _server.Register(RpcMethod.ChatBroadcast, env =>
            {
                var evt = RpcCodec.Deserialize<ChatBroadcastEvt>(env.Payload);
                if (evt?.Msg != null) onChatBroadcast(evt);
                return new RpcEnvelope { Code = 0 };
            });
        }
    }

    public void Start() => _server.Start();

    public string Stats
    {
        get
        {
            double f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            long b = Interlocked.Read(ref _batches);
            double deser = b <= 0 ? 0 : Interlocked.Read(ref _deserTicks) / f / b;
            double deliver = b <= 0 ? 0 : Interlocked.Read(ref _deliverTicks) / f / b;
            double max = Interlocked.Read(ref _deliverMaxTicks) / f;
            long bytes = Interlocked.Read(ref _bytes);
            return $"batches={b} items={_items} missed={_missed} stale={_stale} critical={_critical} empty={_emptyBatches} " +
                   $"deserAvgMs={deser:F2} deliverAvgMs={deliver:F2} deliverMaxMs={max:F1} " +
                   $"avgBytes={(b <= 0 ? 0 : bytes / b)} maxBytes={Interlocked.Read(ref _maxBytes)} " +
                   $"queueAvgMs={_server.AvgQueueMs:F1}";
        }
    }

    private RpcEnvelope HandlePush(RpcEnvelope env)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var batch = RpcCodec.Deserialize<GatewayPushBatch>(env.Payload);
        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        var items = batch?.Items;

        if (items == null || items.Length == 0)
        {
            // 空批次只有两种可能：对端 payload 序列化失败，或协议 bug。
            // 以前这里静默返回 Code=0，导致场景把"整批丢失"计成成功——必须可见。
            Interlocked.Increment(ref _emptyBatches);
            Log.Warn("[gateway-push] 收到空批次（payload 为空或 Items 为 null），整批丢弃");
            return new RpcEnvelope { Code = 400 };
        }

        if (env.PushLane != 0)
        {
            if (env.PushLane is < 1 or > 4) return new RpcEnvelope { Code = 400 };
            foreach (var item in items)
                if (item == null || (item.PlayerId & 3) + 1 != env.PushLane)
                    return new RpcEnvelope { Code = 400 };
        }
        Interlocked.Increment(ref _batches);
        var ack = new RpcEnvelope();
        Interlocked.Add(ref _items, items.Length);

        int payloadBytes = env.Payload?.Length ?? 0;
        Interlocked.Add(ref _bytes, payloadBytes);
        if (payloadBytes > Interlocked.Read(ref _maxBytes)) Interlocked.Exchange(ref _maxBytes, payloadBytes);

        for (int i = 0; i < items.Length; i++)
        {
            var it = items[i];
            PushResult result;
            try { result = _deliver(it); }
            catch (Exception) { ack.PushFaults++; result = PushResult.Rejected; }
            if (result == PushResult.Accepted) continue;
            if (result == PushResult.Stale) { ack.PushStale++; continue; }
            ack.PushRejected++;
            if (Msg.IsDiscardableDownlink(it.MsgId)) continue;
            ack.PushCritical++;
            _resync?.Invoke(it.PlayerId, it.SessionEpoch);
        }

        long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
        Interlocked.Add(ref _deserTicks, t1 - t0);
        Interlocked.Add(ref _deliverTicks, t2 - t1);
        if (t2 - t1 > Interlocked.Read(ref _deliverMaxTicks)) Interlocked.Exchange(ref _deliverMaxTicks, t2 - t1);

        Interlocked.Add(ref _missed, ack.PushRejected);
        Interlocked.Add(ref _stale, ack.PushStale);
        Interlocked.Add(ref _critical, ack.PushCritical);
        return ack;
    }

    public void Dispose() => _server.Dispose();
}
