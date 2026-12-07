using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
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
/// 线程模型（三层，互不阻塞）：
/// ① 场景线程：编码 → 一级队列（无锁、绝不等待网络）；
/// ② flusher 线程（20ms）：按**字节预算**切批 + 按 endpoint 分组 → 投递到发送队列；
/// ③ 每个 endpoint 一个发送任务：**异步** await RPC，同一网关内保持批次顺序。
/// </para>
/// <para>
/// 有界策略：一级队列 <see cref="PushQueuePolicy.MaxQueuedItems"/>、
/// 每 endpoint <see cref="PushQueuePolicy.SenderQueueBatches"/> 批；满了就丢并计数，
/// 绝不阻塞场景线程。
/// </para>
/// </summary>
public sealed class SceneDownlink : IClientDownlink, IDisposable
{
    private const int FlushIntervalMs = 5;

    /// <summary>一次唤醒最多连做几轮切批；队列空则提前退出。</summary>
    private const int MaxFlushRounds = 6;

    private const int MaxBatch = 2000;

    /// <summary>单个玩家 outbox 的硬上限，防止极端视野churn 导致内存无界。</summary>
    private const int MaxOutboxStates = 256;

    /// <summary>
    /// 每个网关的发送分片数（必须是 2 的幂）。
    /// <para>
    /// 单发送任务在登录风暴下会被 RPC 往返延迟卡住（实测 waitMs 300~1400ms），
    /// 按 playerId 分片后同一玩家的消息仍保序，不同玩家可并发发送。
    /// </para>
    /// </summary>
    private const int SenderShards = 4;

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

    /// <summary>一级队列：场景线程写，flusher 读。</summary>
    private readonly ConcurrentQueue<GatewayPushItem> _queue = new();

    /// <summary>玩家 → 待聚合的实体状态（场景线程独占）。</summary>
    private readonly Dictionary<long, PlayerOutbox> _outbox = new();
    private readonly List<long> _pruneBuf = new();
    private long _lastPruneMs;

    private readonly byte[] _scratch = new byte[64 * 1024];

    /// <summary>被网关标记为"下行拥塞"的玩家：level 1 = 半速，level 2 = 四分之一速。</summary>
    private sealed class CongestionState
    {
        public int Tick;
        public byte Level;
    }

    private readonly ConcurrentDictionary<long, CongestionState> _congested = new();

    /// <summary>
    /// 玩家 → 他所在网关的回推地址。
    /// <para>
    /// 多网关部署时，场景**必须**把推送发回玩家实际连接的那台网关，
    /// 否则那台网关查不到本机会话，推送会被静默丢弃。
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<long, (string host, int port)> _routes = new();

    /// <summary>host:port → 发送分片。空 key 表示按服务名（单网关/兼容路径）。</summary>
    private readonly ConcurrentDictionary<string, EndpointSender[]> _senders = new();

    private long _throttled;

    private Thread _flusher;
    private volatile bool _running;

    /// <summary>未最终处置的条目数（一级队列 + 发送队列）。</summary>
    private long _pending;

    private long _sentBatches;
    private long _sentItems;
    private long _dropped;
    private long _droppedByWatermark;
    private long _droppedBySenderQueue;
    private long _criticalDropped;
    private long _senderQueueDepth;
    private long _flushRounds;
    private long _statePackets;
    private long _stateEntities;

    // 批次字节统计：用来证明"没有批次再贴 64KB 上限"
    private long _batchBytesTotal;
    private long _batchBytesMax;
    private long _sentBatchCount;
    private long _oversizeItems;
    private long _encodeFailed;
    private long _payloadRejected;

    // 诊断：单次推送 RPC 的耗时（发送任务内异步统计）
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
        $"pending={Interlocked.Read(ref _pending)} sendQ={Interlocked.Read(ref _senderQueueDepth)} " +
        $"qDrop={Interlocked.Read(ref _droppedByWatermark)} sqDrop={Interlocked.Read(ref _droppedBySenderQueue)} " +
        $"criticalDrop={Interlocked.Read(ref _criticalDropped)} oldestMs={OldestMs()} " +
        $"flushRounds={Interlocked.Read(ref _flushRounds)} " +
        $"statePkts={Interlocked.Read(ref _statePackets)} stateEnts={Interlocked.Read(ref _stateEntities)} " +
        $"outbox={OutboxEntries()} " +
        $"batches={Interlocked.Read(ref _sentBatches)} items={Interlocked.Read(ref _sentItems)} " +
        $"dropped={Interlocked.Read(ref _dropped)} throttled={Interlocked.Read(ref _throttled)} " +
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

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>一级队列头部（最老一条）的等待时长。</summary>
    private long OldestMs()
    {
        if (_queue.TryPeek(out var head))
            return Math.Max(0, Environment.TickCount64 - head.EnqueuedMs);
        return 0;
    }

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

        if (!TryReserveQueueSlot(msgId)) return;

        var body = EncodeBody(msgId, msg);
        if (body == null)
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        _queue.Enqueue(new GatewayPushItem
        {
            PlayerId = playerId,
            MsgId = msgId,
            Body = body,
            EnqueuedMs = Environment.TickCount64,
        });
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

        long enqueuedAt = Environment.TickCount64;

        for (int i = 0; i < playerIds.Count; i++)
        {
            if (!ShouldSend(playerIds[i], msgId))
            {
                Interlocked.Increment(ref _throttled);
                continue;
            }

            if (!TryReserveQueueSlot(msgId)) continue;

            _queue.Enqueue(new GatewayPushItem
            {
                PlayerId = playerIds[i],
                MsgId = msgId,
                Body = body,
                EnqueuedMs = enqueuedAt,
            });
            Interlocked.Increment(ref _pending);
        }
    }

    /// <summary>
    /// 把"其他实体移动"暂存到观察者的 outbox（同 WorldId 覆盖，天然合并）。
    /// <para>场景线程独占，不编码、不入队；由 <see cref="FlushStates"/> 在聚合边界统一打包。</para>
    /// </summary>
    public void StageMove(long playerId, long worldId, float x, float z, float dir)
    {
        var st = MarkDirty(playerId, worldId);
        st.Xcm = (int)(x * 100f);
        st.Zcm = (int)(z * 100f);
        st.Dir = (short)(dir * 100f);
        st.Flags = (byte)EntityStateFlags.Moved;
    }

    /// <summary>暂存怪物状态（位置/HP/AI/目标）。</summary>
    public void StageMonster(long playerId, long worldId, float x, float z, float dir,
                             int hp, byte aiState, long targetWorldId)
    {
        var st = MarkDirty(playerId, worldId);
        st.Xcm = (int)(x * 100f);
        st.Zcm = (int)(z * 100f);
        st.Dir = (short)(dir * 100f);
        st.Hp = hp;
        st.AiState = aiState;
        st.TargetWorldId = targetWorldId;
        st.Flags = (byte)(EntityStateFlags.Moved | EntityStateFlags.Hp
                        | EntityStateFlags.Ai | EntityStateFlags.Target);
    }

    /// <summary>
    /// 聚合边界（每 100ms）：每个玩家一个 <see cref="ResEntityStates"/> 包。
    /// 只发有变化的玩家；发完把 dirty 标记清零、对象留用，稳态零分配。
    /// </summary>
    public void FlushStates(uint serverTick)
    {
        if (_outbox.Count == 0) return;

        long now = Environment.TickCount64;
        if (now - _lastPruneMs >= 5_000)
            PruneOutbox(now);

        foreach (var kv in _outbox)
        {
            var box = kv.Value;
            if (box.Dirty.Count == 0) continue;

            var states = new EntityState[box.Dirty.Count];
            for (int i = 0; i < states.Length; i++) states[i] = box.Dirty[i];

            Send(kv.Key, Msg.ResEntityStates, new ResEntityStates
            {
                States = states,
                ServerTick = serverTick,
            });

            Interlocked.Increment(ref _statePackets);
            Interlocked.Add(ref _stateEntities, states.Length);

            for (int i = 0; i < box.Dirty.Count; i++) box.Dirty[i].Flags = 0;
            box.Dirty.Clear();
        }
    }

    /// <summary>玩家离开场景：丢弃他的 outbox。</summary>
    public void ClearPlayer(long playerId) => _outbox.Remove(playerId);

    /// <summary>
    /// 实体离开某玩家视野：丢弃该玩家 outbox 里的缓存对象，避免长跑字典随 worldId 增长。
    /// 若它刚好在本周期 dirty 里，也一并移除，避免发一条"已离开"的状态。
    /// </summary>
    public void ForgetState(long playerId, long worldId)
    {
        if (!_outbox.TryGetValue(playerId, out var box)) return;
        if (!box.States.TryGetValue(worldId, out var st)) return;

        box.States.Remove(worldId);
        if (st.Flags != 0) box.Dirty.Remove(st);
    }

    private int OutboxEntries()
    {
        int n = 0;
        foreach (var box in _outbox.Values) n += box.States.Count;
        return n;
    }

    /// <summary>单个玩家 outbox 超过上限时，优先淘汰不在 dirty 里的最旧条目。</summary>
    private void TrimOutbox(PlayerOutbox box)
    {
        _pruneBuf.Clear();
        foreach (var kv in box.States)
        {
            if (box.States.Count - _pruneBuf.Count <= MaxOutboxStates) break;
            if (kv.Value.Flags == 0) _pruneBuf.Add(kv.Key);
        }

        for (int i = 0; i < _pruneBuf.Count; i++)
            box.States.Remove(_pruneBuf[i]);
    }

    /// <summary>
    /// 兜底清理：10 秒没被 Stage 过、且不在本周期 dirty 里的实体，从 outbox 删除。
    /// <para>正常路径由 ForgetState 在"离开视野"时即时删除；这里防的是漏网的 worldId。</para>
    /// </summary>
    private void PruneOutbox(long now)
    {
        long cutoff = now - 10_000;

        foreach (var box in _outbox.Values)
        {
            if (box.States.Count == 0) continue;

            _pruneBuf.Clear();
            foreach (var kv in box.States)
            {
                if (kv.Value.Flags == 0 && kv.Value.LastTouchedMs < cutoff)
                    _pruneBuf.Add(kv.Key);
            }

            for (int i = 0; i < _pruneBuf.Count; i++)
                box.States.Remove(_pruneBuf[i]);
        }

        _lastPruneMs = now;
    }

    /// <summary>清除回推路由（玩家离开/超时）。</summary>
    public void ClearRoute(long playerId) => _routes.TryRemove(playerId, out _);

    private EntityState MarkDirty(long playerId, long worldId)
    {
        if (!_outbox.TryGetValue(playerId, out var box))
            _outbox[playerId] = box = new PlayerOutbox();

        if (!box.States.TryGetValue(worldId, out var st))
        {
            st = new EntityState { WorldId = worldId };
            box.States[worldId] = st;
            if (box.States.Count > MaxOutboxStates) TrimOutbox(box);
        }

        if (st.Flags == 0) box.Dirty.Add(st);   // 每周期只入 dirty 一次
        st.LastTouchedMs = Environment.TickCount64;
        return st;
    }

    private sealed class PlayerOutbox
    {
        /// <summary>WorldId → 状态对象（跨周期复用，避免每帧 new）。</summary>
        public readonly Dictionary<long, EntityState> States = new();

        /// <summary>本周期有变化的实体（Flags != 0）。</summary>
        public readonly List<EntityState> Dirty = new();
    }

    /// <summary>
    /// 有界入队：一级队列到上限就丢，场景线程**绝不阻塞**。
    /// 可丢消息记 <c>qDrop</c>；关键消息记 <c>criticalDrop</c> 并每 1024 条打一次 Error。
    /// </summary>
    private bool TryReserveQueueSlot(uint msgId)
    {
        if (PushQueuePolicy.CanAccept(Interlocked.Read(ref _pending))) return true;

        Interlocked.Increment(ref _dropped);

        if (Msg.IsDiscardableDownlink(msgId))
        {
            Interlocked.Increment(ref _droppedByWatermark);
        }
        else
        {
            long n = Interlocked.Increment(ref _criticalDropped);
            if ((n & 1023) == 1)
                Log.Error($"[scene-downlink] 一级队列已满（{PushQueuePolicy.MaxQueuedItems}），关键消息开始丢弃，累计 {n} 条");
        }

        return false;
    }

    /// <summary>
    /// 背压：网关通过 RPC 告知某个玩家下行拥塞。
    /// <para>level 0 恢复；level 1 每 2 个可丢包发 1 个；level 2 每 4 个发 1 个。关键消息照发。</para>
    /// </summary>
    public void SetCongestion(long playerId, byte level)
    {
        if (level > 2) level = 2;

        if (level == 0)
        {
            _congested.TryRemove(playerId, out _);
            return;
        }

        var st = _congested.GetOrAdd(playerId, _ => new CongestionState());
        Volatile.Write(ref st.Level, level);
    }

    private bool ShouldSend(long playerId, uint msgId)
    {
        if (Msg.IsDiscardableDownlink(msgId) == false) return true;   // 关键消息永远发
        if (!_congested.TryGetValue(playerId, out var st)) return true; // 不拥塞，正常发

        return CongestionPolicy.ShouldSend(Volatile.Read(ref st.Level), ref st.Tick);
    }

    private byte[] EncodeBody(uint msgId, IMessage msg)
    {
        int n = _codec.Encode(msgId, 0, Mmo.Shared.Protocol.Channel.Reliable, msg, _scratch);

        // Codec 三态：
        //   n == -1             → 目标缓冲不足（超过单帧上限），真失败
        //   n == FrameHeader.Size → 合法的空消息（protobuf 全默认值/空数组），照常发送
        //   n >  FrameHeader.Size → 正常 payload
        if (n < FrameHeader.Size)
        {
            Interlocked.Increment(ref _encodeFailed);

            string detail = msg switch
            {
                ResEnterAOI aoi => $"ResEnterAOI entities={aoi.Entities?.Length ?? 0}",
                null => "null",
                _ => msg.GetType().Name,
            };

            Log.Error($"[scene-downlink] encode 0x{msgId:X8} 失败（{detail}，scratch={_scratch.Length}B，n={n}），该条丢弃");
            return null;
        }

        if (n == FrameHeader.Size) return Array.Empty<byte>();

        var body = new byte[n - FrameHeader.Size];
        Buffer.BlockCopy(_scratch, FrameHeader.Size, body, 0, body.Length);
        return body;
    }

    // ================================================================
    //  攒批 + 投递（flusher 线程）
    // ================================================================

    private void Loop()
    {
        while (_running)
        {
            try
            {
                Thread.Sleep(FlushIntervalMs);

                // 一次唤醒连做多轮：否则一次只发 56KB，200k 积压要等几十个 sleep 周期。
                for (int round = 0; round < MaxFlushRounds && !_queue.IsEmpty; round++)
                {
                    if (!Flush()) break;
                }
            }
            catch (Exception ex) { Log.Warn($"[scene-downlink] flush failed: {ex.Message}"); }
        }
    }

    /// <summary>切一批并投递。返回 false 表示队列已空（本轮可以提前退出）。</summary>
    private bool Flush()
    {
        if (_queue.IsEmpty) return false;

        var items = new List<GatewayPushItem>(MaxBatch);
        int bytes = 0;

        // 按**字节预算**切批：放不下就留给下一批（20ms 后），不阻塞、不丢。
        // 只按条数切时 2000 × 40B ≈ 80KB，会在 RpcClient 序列化时溢出成空 payload。
        while (items.Count < MaxBatch && _queue.TryPeek(out var next))
        {
            int bodyLen = next.Body?.Length ?? 0;

            if (!PushBatchBudget.CanAppend(bytes, bodyLen)) break;

            if (!_queue.TryDequeue(out var it)) break;

            if (it.Body == null)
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
        }

        if (items.Count == 0) return false;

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
                DispatchGroup(null, 0, kv.Value);
            }
            else
            {
                var parts = kv.Key.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[1], out int port))
                    DispatchGroup(parts[0], port, kv.Value);
                else
                    DispatchGroup(null, 0, kv.Value);
            }
        }

        Interlocked.Increment(ref _flushRounds);
        return true;
    }

    /// <summary>
    /// 把一组推送投递到 endpoint 发送队列。**不等待网络**；
    /// 按 playerId 分片以保证同一玩家保序，分片队列满时丢弃该片并计数。
    /// </summary>
    private void DispatchGroup(string host, int port, List<GatewayPushItem> items)
    {
        if (items.Count == 0) return;

        var senders = GetSenders(host, port);
        int mask = senders.Length - 1;

        if (senders.Length == 1)
        {
            EnqueueShard(senders[0], items);
            return;
        }

        var shards = new List<GatewayPushItem>[senders.Length];
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            int idx = (int)(it.PlayerId & mask);
            (shards[idx] ??= new List<GatewayPushItem>()).Add(it);
        }

        for (int i = 0; i < shards.Length; i++)
        {
            if (shards[i] != null) EnqueueShard(senders[i], shards[i]);
        }
    }

    private void EnqueueShard(EndpointSender sender, List<GatewayPushItem> items)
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

        if (!sender.TryEnqueue(batch))
        {
            Interlocked.Increment(ref _droppedBySenderQueue);
            Interlocked.Add(ref _dropped, items.Count);
            Interlocked.Add(ref _pending, -items.Count);
            Log.Warn($"[scene-downlink] 网关 {sender.Key} 发送队列已满，丢弃 {items.Count} 条（{batchBytes}B）");
            return;
        }

        Interlocked.Increment(ref _senderQueueDepth);
    }

    private EndpointSender[] GetSenders(string host, int port)
    {
        string key = string.IsNullOrEmpty(host) ? "" : host + ":" + port;

        return _senders.GetOrAdd(key, _ =>
        {
            var arr = new EndpointSender[SenderShards];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = new EndpointSender(key + "#" + i, host, port, SendBatchAsync);
            return arr;
        });
    }

    // ================================================================
    //  每 endpoint 一个发送任务
    // ================================================================

    private sealed class EndpointSender
    {
        private readonly BlockingCollection<GatewayPushBatch> _queue;
        private readonly Thread _thread;
        private readonly Func<EndpointSender, GatewayPushBatch, Task> _send;

        public string Key { get; }
        public string Host { get; }
        public int Port { get; }

        public EndpointSender(string key, string host, int port, Func<EndpointSender, GatewayPushBatch, Task> send)
        {
            Key = key;
            Host = host;
            Port = port;
            _send = send;

            // 用独立线程而不是 Task.Run：场景的 EnterScene 同步等待会打满线程池，
            // 发送任务一旦排在线程池里就会被饿死（实测只发出 75 批）。
            _queue = new BlockingCollection<GatewayPushBatch>(
                new ConcurrentQueue<GatewayPushBatch>(), PushQueuePolicy.SenderQueueBatches);

            _thread = new Thread(Run) { Name = "scene-send-" + key, IsBackground = true };
            _thread.Start();
        }

        private void Run()
        {
            foreach (var batch in _queue.GetConsumingEnumerable())
            {
                try
                {
                    _send(this, batch).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Log.Warn($"[scene-downlink] 发送器 {Key} 异常：{ex.Message}");
                }
            }
        }

        public bool TryEnqueue(GatewayPushBatch batch) => _queue.TryAdd(batch);

        public void Complete()
        {
            try { _queue.CompleteAdding(); } catch { }
        }

        public void WaitDrain(int ms)
        {
            try { _thread.Join(ms); } catch { }
        }
    }

    /// <summary>异步发送一批。所有出口（成功/失败/异常）都必须结算 _pending 和队列深度。</summary>
    private async Task SendBatchAsync(EndpointSender sender, GatewayPushBatch batch)
    {
        int count = batch.Items?.Length ?? 0;
        if (count == 0) return;

        int batchBytes = 0;
        for (int i = 0; i < batch.Items.Length; i++)
            batchBytes += PushBatchBudget.ItemBytes(batch.Items[i].Body?.Length ?? 0);

        long t0 = Stopwatch.GetTimestamp();

        try
        {
            // ⚠️ 必须传**空 OpId**！
            // RPC 服务端对非空 OpId 做幂等缓存，如果这里给一个固定值，
            // 第一次推送之后的所有批次都会命中缓存直接返回——数据被静默吞掉。
            // 推送是"流"，天然不幂等，不该进缓存。
            var client = string.IsNullOrEmpty(sender.Host)
                ? RpcClient.For("gatewayrpc")
                : RpcClient.ForEndpoint("gatewayrpc", sender.Host, sender.Port);

            var resp = await client
                .CallAsync(RpcMethod.GatewayPush, batch, timeoutMs: PushTimeoutMs, idempotent: false, opId: "")
                .ConfigureAwait(false);

            if (resp.Code == 413)
            {
                Interlocked.Increment(ref _payloadRejected);
                Interlocked.Add(ref _dropped, count);
                Log.Error($"[scene-downlink] 批次 {batchBytes}B 被 RPC 拒绝（payload 超限），丢弃 {count} 条");
            }
            else if (resp.Code != 0)
            {
                Interlocked.Add(ref _dropped, count);
                Log.Warn($"[scene-downlink] push 失败 code={resp.Code} {resp.Error}，丢弃 {count} 条");
            }
            else
            {
                Interlocked.Increment(ref _sentBatches);
                Interlocked.Add(ref _sentItems, count);
            }
        }
        catch (Exception ex)
        {
            Interlocked.Add(ref _dropped, count);
            Log.Warn($"[scene-downlink] push 异常：{ex.Message}，丢弃 {count} 条");
        }
        finally
        {
            Interlocked.Add(ref _pending, -count);
            Interlocked.Decrement(ref _senderQueueDepth);

            long dt = Stopwatch.GetTimestamp() - t0;
            Interlocked.Increment(ref _rpcCalls);
            Interlocked.Add(ref _rpcTicks, dt);
            if (dt > Interlocked.Read(ref _rpcMaxTicks)) Interlocked.Exchange(ref _rpcMaxTicks, dt);
        }
    }

    public void Dispose()
    {
        _running = false;

        // 1) 先停生产者（flusher），避免它在 Complete 之后继续投递
        try { _flusher?.Join(500); } catch { }

        // 2) 把一级队列剩余条目投递出去
        try { Flush(); } catch { }

        // 3) 关闭发送队列，给发送任务最多 2 秒把剩余批次发完
        foreach (var arr in _senders.Values)
            foreach (var s in arr) s.Complete();

        int deadline = Environment.TickCount + 2000;
        foreach (var arr in _senders.Values)
        {
            foreach (var s in arr)
            {
                int remain = deadline - Environment.TickCount;
                if (remain <= 0) break;
                s.WaitDrain(remain);
            }
        }
    }
}
