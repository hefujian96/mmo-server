using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Scene;

/// <summary>
/// 场景 → 网关的**批量推送通道**。
/// <para>
/// 场景线程每个 Tick 会调用成百上千次 <see cref="Send"/>，
/// 如果每次都发一次 RPC，网络和网关都会被压垮（1 万玩家 × 10Hz = 10 万次/秒）。
/// </para>
/// <para>
/// 所以这里是**攒批**：把包先放进队列，由一个专门的线程每 20ms 取一批，
/// 用**一次 RPC** 发给网关，网关再逐个写回客户端连接。
/// </para>
/// <para>
/// 代价：多 0~20ms 延迟（对 MMO 客户端完全无感）；收益：RPC 次数降 2~3 个数量级。
/// </para>
/// </summary>
public sealed class SceneDownlink : IClientDownlink, IDisposable
{
    private const int FlushIntervalMs = 20;
    private const int MaxBatch = 2000;

    /// <summary>
    /// 单次推送 RPC 的超时。
    /// <para>
    /// 新建 endpoint 客户端的第一批要付 TCP 握手 + 启动期网关繁忙，
    /// 稳态 RTT 只有 1ms 级；给 3 秒是为了不让启动瞬间整批超时丢失。
    /// </para>
    /// </summary>
    private const int PushTimeoutMs = 3000;

    private readonly MessageRegistry _registry = MessageRegistry.CreateDefault();
    private readonly ProtobufNetCodec _codec;

    private readonly ConcurrentQueue<GatewayPushItem> _queue = new();
    private readonly byte[] _scratch = new byte[64 * 1024];

    /// <summary>被网关标记为"下行拥塞"的玩家。</summary>
    private readonly ConcurrentDictionary<long, byte> _congested = new();

    /// <summary>
    /// 玩家 → 他所在网关的回推地址。
    /// <para>
    /// 多网关部署时，场景**必须**把推送发回玩家实际连接的那台网关，
    /// 否则那台网关查不到本机会话，推送会被静默丢弃。
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<long, (string host, int port)> _routes = new();

    private int _tick;
    private long _throttled;

    private Thread _flusher;
    private volatile bool _running;
    private long _pending;
    private long _sentBatches;
    private long _sentItems;
    private long _dropped;

    // 批次字节统计：用来证明"没有批次再贴 64KB 上限"
    private long _batchBytesTotal;
    private long _batchBytesMax;
    private long _sentBatchCount;
    private long _oversizeItems;
    private long _encodeFailed;
    private long _payloadRejected;

    // 诊断：单次推送 RPC 的耗时（场景侧同步等待）
    private long _rpcTicks;
    private long _rpcMaxTicks;
    private long _rpcCalls;

    public SceneDownlink()
    {
        _codec = new ProtobufNetCodec(_registry);
        _registry.Add(Msg.RpcEnvelopeId, typeof(RpcEnvelope));
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        _flusher = new Thread(Loop) { Name = "scene-downlink", IsBackground = true };
        _flusher.Start();
    }

    /// <summary>
    /// 登记/清除玩家的回推路由。进场景时登记，离开时清除。
    /// <para>port ≤ 0 表示清除。</para>
    /// </summary>
    public void SetRoute(long playerId, string host, int port)
    {
        if (string.IsNullOrEmpty(host) || port <= 0)
        {
            _routes.TryRemove(playerId, out _);
            return;
        }

        _routes[playerId] = (host, port);
    }

    public string Stats =>
        $"pending={Interlocked.Read(ref _pending)} batches={_sentBatches} items={_sentItems} " +
        $"dropped={_dropped} throttled={Interlocked.Read(ref _throttled)} " +
        $"batchKB={AvgBatchKB():F1}/{Interlocked.Read(ref _batchBytesMax) / 1024.0:F1} " +
        $"oversize={Interlocked.Read(ref _oversizeItems)} encodeFail={Interlocked.Read(ref _encodeFailed)} " +
        $"payloadRejected={Interlocked.Read(ref _payloadRejected)} " +
        $"congested={_congested.Count} routes={_routes.Count} " +
        $"rpcAvgMs={AvgRpcMs():F1} rpcMaxMs={TicksToMs(Interlocked.Read(ref _rpcMaxTicks)):F1} " +
        $"gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} " +
        $"gcPauseMs={GC.GetTotalPauseDuration().TotalMilliseconds:F0} heapMB={GC.GetTotalMemory(false) >> 20} " +
        $"tpPending={ThreadPool.PendingWorkItemCount} tpThreads={ThreadPool.ThreadCount} " +
        RpcDiag.Snapshot();

    private double AvgBatchKB()
    {
        long n = Interlocked.Read(ref _sentBatchCount);
        return n <= 0 ? 0 : Interlocked.Read(ref _batchBytesTotal) / (double)n / 1024.0;
    }

    private double AvgRpcMs()
    {
        long calls = Interlocked.Read(ref _rpcCalls);
        return calls <= 0 ? 0 : TicksToMs(Interlocked.Read(ref _rpcTicks)) / calls;
    }

    private static double TicksToMs(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    // ================================================================
    //  IClientDownlink（只在场景线程调用）
    // ================================================================

    public void Send(long playerId, uint msgId, IMessage msg)
    {
        if (!ShouldSend(playerId, msgId))
        {
            Interlocked.Increment(ref _throttled);
            return;
        }

        var body = EncodeBody(msgId, msg);
        if (body == null)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        _queue.Enqueue(new GatewayPushItem { PlayerId = playerId, MsgId = msgId, Body = body });
        Interlocked.Increment(ref _pending);
    }

    public void Broadcast(IReadOnlyList<long> playerIds, uint msgId, IMessage msg)
    {
        if (playerIds == null || playerIds.Count == 0) return;

        // 广播只编码一次，多个玩家复用同一个 byte[]
        var body = EncodeBody(msgId, msg);
        if (body == null)
        {
            Interlocked.Add(ref _dropped, playerIds.Count);
            return;
        }

        for (int i = 0; i < playerIds.Count; i++)
        {
            if (!ShouldSend(playerIds[i], msgId))
            {
                Interlocked.Increment(ref _throttled);
                continue;
            }

            _queue.Enqueue(new GatewayPushItem { PlayerId = playerIds[i], MsgId = msgId, Body = body });
            Interlocked.Increment(ref _pending);
        }
    }

    /// <summary>
    /// 背压：网关通过 RPC 告知某个玩家下行拥塞。
    /// <para>level 0 恢复；level ≥ 1 时对**可丢消息**降频（隔一次发一次），关键消息照发。</para>
    /// </summary>
    public void SetCongestion(long playerId, byte level)
    {
        if (level == 0) _congested.TryRemove(playerId, out _);
        else _congested[playerId] = level;
    }

    private bool ShouldSend(long playerId, uint msgId)
    {
        if (Msg.IsDiscardableDownlink(msgId) == false) return true;   // 关键消息永远发
        if (!_congested.ContainsKey(playerId)) return true;           // 不拥塞，正常发

        // 拥塞：状态包隔一次发一次
        return (Interlocked.Increment(ref _tick) & 1) == 0;
    }

    private byte[] EncodeBody(uint msgId, IMessage msg)
    {
        int n = _codec.Encode(msgId, 0, Channel.Reliable, msg, _scratch);
        if (n <= FrameHeader.Size)
        {
            Interlocked.Increment(ref _encodeFailed);
            Log.Error($"[scene-downlink] encode 0x{msgId:X8} 失败（消息体超过 {_scratch.Length}B），该条丢弃");
            return null;
        }

        var body = new byte[n - FrameHeader.Size];
        Buffer.BlockCopy(_scratch, FrameHeader.Size, body, 0, body.Length);
        return body;
    }

    // ================================================================
    //  攒批发送
    // ================================================================

    private void Loop()
    {
        while (_running)
        {
            try { Thread.Sleep(FlushIntervalMs); Flush(); }
            catch (Exception ex) { Log.Warn($"[scene-downlink] flush failed: {ex.Message}"); }
        }
    }

    private void Flush()
    {
        if (_queue.IsEmpty) return;

        var items = new List<GatewayPushItem>(MaxBatch);
        int bytes = 0;

        // 按**字节预算**切批：放不下就留给下一批（20ms 后），不阻塞、不丢。
        // 只按条数切时 2000 × 40B ≈ 80KB，会在 RpcClient 序列化时溢出成空 payload。
        while (items.Count < MaxBatch && _queue.TryPeek(out var next))
        {
            int bodyLen = next.Body?.Length ?? 0;

            if (!PushBatchBudget.CanAppend(bytes, bodyLen)) break;

            if (!_queue.TryDequeue(out var it)) break;

            if (it.Body == null || it.Body.Length == 0)
            {
                Interlocked.Decrement(ref _pending);
                Interlocked.Increment(ref _dropped);
                continue;
            }

            // 单条就超过整个批次预算：单独成批并告警（否则会永远卡住队列）
            if (bytes == 0 && PushBatchBudget.ItemBytes(bodyLen) > PushBatchBudget.MaxBatchBytes)
            {
                Interlocked.Increment(ref _oversizeItems);
                Log.Warn($"[scene-downlink] 单条推送 {PushBatchBudget.ItemBytes(bodyLen)}B 超过批次预算，单独成批 pid={it.PlayerId} msg=0x{it.MsgId:X8}");
            }

            items.Add(it);
            bytes += PushBatchBudget.ItemBytes(bodyLen);
            Interlocked.Decrement(ref _pending);
        }

        if (items.Count == 0) return;

        // 按"玩家所在网关"分组。没有路由的走默认服务名（单网关场景）。
        var groups = new Dictionary<string, List<GatewayPushItem>>(StringComparer.Ordinal);

        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];

            string key = "";
            if (_routes.TryGetValue(it.PlayerId, out var ep)) key = ep.host + ":" + ep.port;

            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<GatewayPushItem>();
                groups[key] = list;
            }

            list.Add(it);
        }

        foreach (var kv in groups)
        {
            if (kv.Key.Length == 0)
            {
                SendGroup(null, 0, kv.Value);
            }
            else
            {
                var parts = kv.Key.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[1], out int port))
                    SendGroup(parts[0], port, kv.Value);
                else
                    SendGroup(null, 0, kv.Value);
            }
        }
    }

    /// <summary>发给某一台网关；host 为空表示按服务名（单网关/兼容路径）。</summary>
    private void SendGroup(string host, int port, List<GatewayPushItem> items)
    {
        if (items.Count == 0) return;

        var batch = new GatewayPushBatch { Items = items.ToArray() };

        int batchBytes = 0;
        for (int i = 0; i < items.Count; i++)
            batchBytes += PushBatchBudget.ItemBytes(items[i].Body?.Length ?? 0);

        Interlocked.Increment(ref _sentBatchCount);
        Interlocked.Add(ref _batchBytesTotal, batchBytes);
        if (batchBytes > Interlocked.Read(ref _batchBytesMax))
            Interlocked.Exchange(ref _batchBytesMax, batchBytes);

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();

        try
        {
            // ⚠️ 必须传**空 OpId**！
            // RPC 服务端对非空 OpId 做幂等缓存，如果这里给一个固定值，
            // 第一次推送之后的所有批次都会命中缓存直接返回——数据被静默吞掉。
            // 推送是"流"，天然不幂等，不该进缓存。
            var client = string.IsNullOrEmpty(host)
                ? RpcClient.For("gatewayrpc")
                : RpcClient.ForEndpoint("gatewayrpc", host, port);

            var resp = client
                .CallAsync(RpcMethod.GatewayPush, batch, timeoutMs: PushTimeoutMs, idempotent: false,
                           opId: "")
                .GetAwaiter().GetResult();

            if (resp.Code == 413)
            {
                Interlocked.Increment(ref _payloadRejected);
                _dropped += items.Count;
                Log.Error($"[scene-downlink] 批次 {batchBytes}B 被 RPC 拒绝（payload 超限），丢弃 {items.Count} 条");
            }
            else if (resp.Code != 0)
            {
                _dropped += items.Count;
                Log.Warn($"[scene-downlink] push 失败 code={resp.Code} {resp.Error}，丢弃 {items.Count} 条");
            }
            else
            {
                _sentBatches++;
                _sentItems += items.Count;
            }
        }
        catch (Exception ex)
        {
            _dropped += items.Count;
            Log.Warn($"[scene-downlink] push 异常：{ex.Message}，丢弃 {items.Count} 条");
        }
        finally
        {
            long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            Interlocked.Increment(ref _rpcCalls);
            Interlocked.Add(ref _rpcTicks, dt);
            if (dt > Interlocked.Read(ref _rpcMaxTicks)) Interlocked.Exchange(ref _rpcMaxTicks, dt);
        }
    }

    public void Dispose()
    {
        _running = false;
        try { Flush(); } catch { }
        _flusher?.Join(500);
    }
}
