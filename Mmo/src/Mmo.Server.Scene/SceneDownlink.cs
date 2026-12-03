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
/// 场景 → 网关的**批量推送通道**（M5-2）。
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

    private readonly MessageRegistry _registry = MessageRegistry.CreateDefault();
    private readonly ProtobufNetCodec _codec;

    private readonly ConcurrentQueue<GatewayPushItem> _queue = new();
    private readonly byte[] _scratch = new byte[64 * 1024];

    /// <summary>被网关标记为"下行拥塞"的玩家（M5-17 背压）。</summary>
    private readonly ConcurrentDictionary<long, byte> _congested = new();

    private int _tick;
    private long _throttled;

    private Thread _flusher;
    private volatile bool _running;
    private long _pending;
    private long _sentBatches;
    private long _sentItems;
    private long _dropped;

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

    public string Stats =>
        $"pending={Interlocked.Read(ref _pending)} batches={_sentBatches} items={_sentItems} " +
        $"dropped={_dropped} throttled={Interlocked.Read(ref _throttled)} congested={_congested.Count}";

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
        if (body == null) return;

        _queue.Enqueue(new GatewayPushItem { PlayerId = playerId, MsgId = msgId, Body = body });
        Interlocked.Increment(ref _pending);
    }

    public void Broadcast(IReadOnlyList<long> playerIds, uint msgId, IMessage msg)
    {
        if (playerIds == null || playerIds.Count == 0) return;

        // 广播只编码一次，多个玩家复用同一个 byte[]
        var body = EncodeBody(msgId, msg);
        if (body == null) return;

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
    /// 背压（M5-17）：网关通过 RPC 告知某个玩家下行拥塞。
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
            Log.Warn($"[scene-downlink] encode 0x{msgId:X8} 失败");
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
        while (items.Count < MaxBatch && _queue.TryDequeue(out var it))
        {
            items.Add(it);
            Interlocked.Decrement(ref _pending);
        }

        if (items.Count == 0) return;

        var batch = new GatewayPushBatch { Items = items.ToArray() };

        try
        {
            // ⚠️ 必须传**空 OpId**！
            // RPC 服务端对非空 OpId 做幂等缓存，如果这里给一个固定值，
            // 第一次推送之后的所有批次都会命中缓存直接返回——数据被静默吞掉。
            // 推送是"流"，天然不幂等，不该进缓存。
            var resp = RpcClient.For("gatewayrpc")
                .CallAsync(RpcMethod.GatewayPush, batch, timeoutMs: 1000, idempotent: false,
                           opId: "")
                .GetAwaiter().GetResult();

            if (resp.Code != 0)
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
    }

    public void Dispose()
    {
        _running = false;
        try { Flush(); } catch { }
        _flusher?.Join(500);
    }
}
