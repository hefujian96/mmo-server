using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Collections;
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
/// ② 单分批线程使用 5 ms 合并窗口，按目标和玩家分片切批。
/// ③ 每个目标四个有界 FIFO，片内有序，不要求跨玩家全序。
/// </para>
/// <para>
/// 有界策略：一级队列 <see cref="PushQueuePolicy.MaxQueuedItems"/>、
/// 每分片 <see cref="PushQueuePolicy.SenderQueueBatches"/> 批，预留必要消息空间。
/// </para>
/// </summary>
public sealed partial class SceneDownlink : IClientDownlink, IDisposable
{
    /// <summary>
    /// 合并窗口（毫秒）：先攒这么久再切批。
    /// <para>
    /// 切得太勤会把批次切碎——实测"入队即切"时每批只有 3.3KB，
    /// 批次数量暴涨到 3.4k/s，直接把 4 个发送分片的队列打满（sqDrop 13 万）。
    /// </para>
    /// </summary>
    private const int BatchWindowMs = 5;

    /// <summary>
    /// 积压超过这个字节数就提前结束等待、立刻切批。
    /// 用于突发（登录潮/群体事件）时不等满窗口，避免尾延迟。
    /// </summary>
    private const int BurstWakeBytes = 512 * 1024;

    /// <summary>一次唤醒最多连做几轮切批；队列空或到水位就提前退出。</summary>
    private const int MaxFlushRounds = 32;

    private const int MaxBatch = 2000;

    /// <summary>
    /// 单轮总字节预算 = 每个 shard 满预算 × 分片数。
    /// <para>
    /// 旧实现先把 56KB 切出来、再按 4 个 shard 均分，每批只有 14KB；
    /// 现在每个 shard 各自拿满 56KB，所以单轮上限是 224KB。
    /// </para>
    /// </summary>
    private const int RoundByteCap = PushBatchBudget.MaxBatchBytes * SenderShards;

    /// <summary>单轮总条数预算（与字节预算互相兜底）。</summary>
    private const int RoundItemCap = MaxBatch * SenderShards;

    /// <summary>
    /// 单个玩家 outbox 的硬上限，防止极端视野 churn 导致内存无界。
    /// <para>
    /// 这是**兜底**，不是常态：正常情况下实体离开视野时由 ForgetState 即时删除。
    /// 实测教训：上限设 256 时，视野 282 的密集场景会每插一条就全表扫描一次 TrimOutbox，
    /// 直接变成 O(n²)，fps 从 16.6 掉到 5.7。所以这里放宽上限 + 用滞回批量裁剪。
    /// </para>
    /// </summary>
    private const int MaxOutboxStates = 512;

    /// <summary>超过上限多少才触发一次裁剪（滞回）。避免"每插入一条都扫全表"。</summary>
    private const int OutboxTrimSlack = 64;

    /// <summary>outbox 条目总数快照（场景线程写，日志线程读）。</summary>
    private int _statOutboxEntries;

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

    [ThreadStatic] private static byte[] _encodeScratch;
    private long _combatEvents;
    private long _combatPkts;
    private long _combatDropped;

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
    /// <summary>
    /// 玩家 → 回推地址。Key 在 <see cref="SetRoute"/> 时算好一次，
    /// 热路径只做一次字典查表 + 引用拷贝，不再每个 item 拼一次字符串。
    /// </summary>
    private sealed class RouteInfo
    {
        public string Host;
        public int Port;
        public string Key;
        public long SessionEpoch;
        public int RecoveryPending;
        public int Stopped;
    }

    private readonly ConcurrentDictionary<long, RouteInfo> _routes = new();

    /// <summary>host:port → 发送分片。空 key 表示按服务名（单网关/兼容路径）。</summary>
    private readonly ConcurrentDictionary<string, EndpointSender[]> _senders = new();

    private long _throttled, _stoppedRoutes, _offlineSkipped;

    // 仅暂停当前路由。不得删除它后回落到无代次的默认网关，也不影响离场与位置保存。
    public bool StopPush(long player, long epoch)
    {
        if (epoch <= 0 || !_routes.TryGetValue(player, out var route) || route.SessionEpoch != epoch) return false;
        if (Interlocked.Exchange(ref route.Stopped, 1) == 0) Interlocked.Increment(ref _stoppedRoutes);
        return true;
    }

    private bool IsOffline(long player)
    {
        if (!_routes.TryGetValue(player, out var route) || Volatile.Read(ref route.Stopped) == 0) return false;
        Interlocked.Increment(ref _offlineSkipped);
        return true;
    }

    private Thread _flusher;
    private volatile bool _running;

    /// <summary>
    /// 生产者 → flusher 的工作信号。
    /// <para>
    /// 旧实现靠 <c>Sleep(5)</c> 轮询，Windows 上实际 15.6ms，flusher 95% 的时间在睡；
    /// 现在入队就 <see cref="SignalFlusher"/> 立刻叫醒，空闲才用 1ms 兜底等待。
    /// </para>
    /// </summary>
    private readonly SemaphoreSlim _workSignal = new(0, 1);
    private int _workPending;

    /// <summary>一级队列里还没切批的字节数（用于判断突发/水位，不参与正确性）。</summary>
    private long _queuedBytes;

    /// <summary>未最终处置的条目数（一级队列 + 发送队列）。</summary>
    private long _pending;

    private long _sentBatches;
    private long _sentItems;
    private long _dropped;
    private long _droppedByWatermark;
    private long _droppedBySenderQueue;
    private long _shed, _refusedItems, _stale, _invalidItems, _watermarkCritical, _beforeQueueDrop;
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

    // ================================================================
    //  诊断：下行生产画像（只观测，不改变任何发送行为）
    //
    //  目的：回答"生产到底由哪些消息构成"，以及"flusher 到底是睡掉了吞吐
    //  还是算满了"。没有这两组数，调 MaxFlushRounds / 唤醒方式都是猜。
    // ================================================================

    /// <summary>一个消息号的窗口计数。字段用 Interlocked 访问。</summary>
    private sealed class MsgStat
    {
        /// <summary>成功进入一级队列的条数（= 场景真正生产的条数）。</summary>
        public long Enqueued;

        /// <summary>对应 body 字节数（不含 16B 帧头与 RPC 信封）。</summary>
        public long Bytes;

        /// <summary>入队前后被丢弃（一级队列满 / 编码失败 / 发送队列满）。RPC 失败另计。</summary>
        public long Dropped;

        /// <summary>因网关拥塞被主动降频跳过。</summary>
        public long Throttled;
    }

    private readonly ConcurrentDictionary<uint, MsgStat> _byMsg = new();

    /// <summary>上一窗口的计数快照（<see cref="ProfileLines"/> 独占）。</summary>
    private readonly Dictionary<uint, (long enq, long bytes, long dropped, long throttled)> _profilePrev = new();
    private readonly object _profileLock = new();
    private long _profileLastTicks = Stopwatch.GetTimestamp();

    // 上一窗口的全局计数（算速率用）
    private long _prevSentItems, _prevSentBatches, _prevStatePkts, _prevStateEntities, _prevBatchBytes;
    private long _prevWakeups, _prevWakeupRounds, _prevRoundTicks, _prevSlowRounds;
    private long _prevSleepTicks, _prevWorkTicks, _prevIdleWakeups;
    private long _prevCombatEvents, _prevCombatPkts;

    /// <summary>状态包内实体数峰值（视野密度最直接的证据）。</summary>
    private long _stateEntsMax;

    // flusher 计时：每次唤醒睡多久、醒来干多久、每轮多久
    private long _wakeups;
    private long _wakeupRounds;
    private long _idleWakeups;
    private long _sleepTicks;
    private long _sleepMaxTicks;
    private long _workTicks;
    private long _roundTicks;
    private long _roundMaxTicks;
    private long _slowRounds;

    /// <summary>单轮超过这个时长算"慢轮"（2ms）。慢轮多说明瓶颈在 flusher 本身而不是唤醒频率。</summary>
    private static readonly long SlowRoundTicks = Stopwatch.Frequency * 2 / 1000;

    public SceneDownlink()
    {
        _codec = new ProtobufNetCodec(_registry);
        _registry.Add(Msg.RpcEnvelopeId, typeof(RpcEnvelope));
        RegisterKnownMessages();
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        _flusher = new Thread(Loop) { Name = "scene-downlink", IsBackground = true };
        _recoveryTask = RecoverAsync();
        _flusher.Start();
    }

    /// <summary>
    /// 登记/清除玩家的回推路由。进场景时登记，离开时清除。
    /// <para>port ≤ 0 表示清除。</para>
    /// </summary>
    public void SetRoute(long playerId, string host, int port, long sessionEpoch = 0)
    {
        if (string.IsNullOrEmpty(host) || port <= 0)
        {
            _routes.TryRemove(playerId, out _);
            return;
        }

        _routes[playerId] = new RouteInfo { Host = host, Port = port, Key = host + ":" + port, SessionEpoch = sessionEpoch };
    }

    public string Stats =>
        $"pending={Interlocked.Read(ref _pending)} queuedKB={Interlocked.Read(ref _queuedBytes) >> 10} " +
        $"sendQ={Interlocked.Read(ref _senderQueueDepth)} stoppedRoutes={_stoppedRoutes} offlineSkipped={_offlineSkipped} " +
        $"qDrop={Interlocked.Read(ref _droppedByWatermark)} sqDrop={Interlocked.Read(ref _droppedBySenderQueue)} " +
        $"shed={_shed} ageShed={_ageShed} expired={_expired} sqRejected={_refusedItems} stale={_stale} invalidItems={_invalidItems} qCritical={_watermarkCritical} " +
        $"rpcFailed={_rpcFailed} rpcUnknown={_rpcUnknown} gwStale={_gatewayStale} gwRejected={_gatewayRejected} gwFaults={_gatewayErrors} " +
        $"resyncAck={_recoverySent} resyncFailed={_recoveryFailed} resyncStale={_recoveryStale} " +
        $"criticalDrop={Interlocked.Read(ref _criticalDropped)} oldestMs={OldestMs()} " +
        $"flushRounds={Interlocked.Read(ref _flushRounds)} " +
        $"statePkts={Interlocked.Read(ref _statePackets)} stateEnts={Interlocked.Read(ref _stateEntities)} " +
        $"entsPerState={EntsPerState():F1}/{Interlocked.Read(ref _stateEntsMax)} " +
        $"combatPkts={Interlocked.Read(ref _combatPkts)} combatEvents={Interlocked.Read(ref _combatEvents)} " +
        $"combatClip={Interlocked.Read(ref _combatDropped)} " +
        $"roundAvgUs={RoundAvgUs():F0} roundMaxMs={TicksToMs(Interlocked.Read(ref _roundMaxTicks)):F1} " +
        $"slowRounds={Interlocked.Read(ref _slowRounds)} wakeups={Interlocked.Read(ref _wakeups)} " +
        $"sleepAvgMs={SleepAvgMs():F1} workAvgMs={WorkAvgMs():F2} " +
        $"outbox={_statOutboxEntries} " +
        $"batches={Interlocked.Read(ref _sentBatches)} items={Interlocked.Read(ref _sentItems)} " +
        $"dropped={Interlocked.Read(ref _dropped)} throttled={Interlocked.Read(ref _throttled)} " +
        $"batchKB={AvgBatchKB():F1}/{Interlocked.Read(ref _batchBytesMax) / 1024.0:F1} " +
        $"oversize={Interlocked.Read(ref _oversizeItems)} encodeFail={Interlocked.Read(ref _encodeFailed)} " +
        $"payloadRejected={Interlocked.Read(ref _payloadRejected)} " +
        $"congested={_congested.Count} routes={_routes.Count} " +
                   $"poolHit={Interlocked.Read(ref _poolHit)} poolMiss={Interlocked.Read(ref _poolMiss)} pooled={_pooledBodies} " +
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

    // ================================================================
    //  诊断：按消息号统计 + flusher 计时
    // ================================================================

    /// <summary>场景会往下行发的消息号（预注册，避免热路径上分配 MsgStat）。</summary>
    private static readonly (uint Id, string Name)[] KnownDownlink =
    {
        (Msg.ResEnterAOI, nameof(Msg.ResEnterAOI)),
        (Msg.ResLeaveAOI, nameof(Msg.ResLeaveAOI)),
        (Msg.ResEntityEnter, nameof(Msg.ResEntityEnter)),
        (Msg.ResEntityLeave, nameof(Msg.ResEntityLeave)),
        (Msg.ResEntitySync, nameof(Msg.ResEntitySync)),
        (Msg.ResMoveTo, nameof(Msg.ResMoveTo)),
        (Msg.ResSyncStatus, nameof(Msg.ResSyncStatus)),
        (Msg.ResMonsterState, nameof(Msg.ResMonsterState)),
        (Msg.ResEntityStates, nameof(Msg.ResEntityStates)),
        (Msg.ResDropSpawn, nameof(Msg.ResDropSpawn)),
        (Msg.ResPickup, nameof(Msg.ResPickup)),
        (Msg.ResCast, nameof(Msg.ResCast)),
        (Msg.ResCastStart, nameof(Msg.ResCastStart)),
        (Msg.ResCastInterrupt, nameof(Msg.ResCastInterrupt)),
        (Msg.ResDamage, nameof(Msg.ResDamage)),
        (Msg.ResHeal, nameof(Msg.ResHeal)),
        (Msg.ResAuraChange, nameof(Msg.ResAuraChange)),
        (Msg.ResDeath, nameof(Msg.ResDeath)),
        (Msg.ResRevive, nameof(Msg.ResRevive)),
        (Msg.ResCombatBatch, nameof(Msg.ResCombatBatch)),
        (Msg.ResPlayerVitals, nameof(Msg.ResPlayerVitals)),
        (Msg.ResExpGain, nameof(Msg.ResExpGain)),
    };

    private static readonly Dictionary<uint, string> MsgNames = BuildMsgNames();

    private static Dictionary<uint, string> BuildMsgNames()
    {
        var d = new Dictionary<uint, string>(KnownDownlink.Length);
        for (int i = 0; i < KnownDownlink.Length; i++)
            d[KnownDownlink[i].Id] = KnownDownlink[i].Name;
        return d;
    }

    private void RegisterKnownMessages()
    {
        for (int i = 0; i < KnownDownlink.Length; i++)
            _byMsg[KnownDownlink[i].Id] = new MsgStat();
    }

    private MsgStat StatOf(uint msgId) => _byMsg.GetOrAdd(msgId, static _ => new MsgStat());

    private static void StatEnqueue(MsgStat s, int bytes)
    {
        Interlocked.Increment(ref s.Enqueued);
        Interlocked.Add(ref s.Bytes, bytes);
    }

    private static string NameOf(uint msgId)
        => MsgNames.TryGetValue(msgId, out var n) ? n : "0x" + msgId.ToString("X8");

    /// <summary>
    /// 采样窗口内的下行画像：每个消息号一行 + flusher 一行。
    /// <para>
    /// 只给日志线程调用：内部有锁，并且会推进"上一窗口快照"。
    /// 输出全部 ASCII 键，方便 <c>grep "\[downlink.type\]"</c>。
    /// </para>
    /// </summary>
    public List<string> ProfileLines(int onlinePlayers = 0)
    {
        var lines = new List<string>(24);

        lock (_profileLock)
        {
            long now = Stopwatch.GetTimestamp();
            double dt = (now - _profileLastTicks) / (double)Stopwatch.Frequency;
            if (dt < 0.001) dt = 0.001;
            _profileLastTicks = now;

            var rows = new List<(uint id, double items, double bytes, double dropped, double throttled, double avgB)>(_byMsg.Count);
            double totalItems = 0, totalBytes = 0, totalThrottle = 0;

            foreach (var kv in _byMsg)
            {
                var s = kv.Value;

                long enq = Interlocked.Read(ref s.Enqueued);
                long by = Interlocked.Read(ref s.Bytes);
                long dr = Interlocked.Read(ref s.Dropped);
                long th = Interlocked.Read(ref s.Throttled);

                _profilePrev.TryGetValue(kv.Key, out var prev);

                double dItems = (enq - prev.enq) / dt;
                double dBytes = (by - prev.bytes) / dt;
                double dDrop = (dr - prev.dropped) / dt;
                double dThr = (th - prev.throttled) / dt;

                _profilePrev[kv.Key] = (enq, by, dr, th);

                if (dItems <= 0 && dBytes <= 0 && dDrop <= 0 && dThr <= 0) continue;

                rows.Add((kv.Key, dItems, dBytes, dDrop, dThr, dItems > 0 ? dBytes / dItems : 0));
                totalItems += dItems;
                totalBytes += dBytes;
                totalThrottle += dThr;
            }

            rows.Sort(static (a, b) => b.items.CompareTo(a.items));

            long sentItems = Interlocked.Read(ref _sentItems);
            long sentBatches = Interlocked.Read(ref _sentBatches);
            long statePkts = Interlocked.Read(ref _statePackets);
            long stateEnts = Interlocked.Read(ref _stateEntities);
            long batchBytes = Interlocked.Read(ref _batchBytesTotal);

            double deliveredItems = (sentItems - _prevSentItems) / dt;
            double deliveredBatches = (sentBatches - _prevSentBatches) / dt;
            double deliveredBytes = (batchBytes - _prevBatchBytes) / dt;
            double statePktRate = (statePkts - _prevStatePkts) / dt;
            double stateEntRate = (stateEnts - _prevStateEntities) / dt;

            long combatEvents = Interlocked.Read(ref _combatEvents);
            long combatPkts = Interlocked.Read(ref _combatPkts);
            double combatEventRate = (combatEvents - _prevCombatEvents) / dt;
            double combatPktRate = (combatPkts - _prevCombatPkts) / dt;

            _prevSentItems = sentItems;
            _prevSentBatches = sentBatches;
            _prevStatePkts = statePkts;
            _prevStateEntities = stateEnts;
            _prevBatchBytes = batchBytes;
            _prevCombatEvents = combatEvents;
            _prevCombatPkts = combatPkts;

            // 分片、路由和网关拒绝都已计入 Enqueued，不能再算一次生产。
            long beforeDrop = Interlocked.Read(ref _beforeQueueDrop);
            long dropped = Interlocked.Read(ref _dropped);
            double attempted = totalItems + (beforeDrop - _prevBeforeDrop) / dt;
            double totalDrop = (dropped - _prevDrop) / dt;
            _prevBeforeDrop = beforeDrop;
            _prevDrop = dropped;
            string perPlayer = onlinePlayers > 0
                ? $" perPlayer={FormatRate(attempted / onlinePlayers)}/s"
                : "";
            double dropShare = attempted > 0 ? totalDrop * 100.0 / attempted : 0;

            lines.Add($"[downlink.types] win={dt.ToString("F1", CultureInfo.InvariantCulture)}s types={rows.Count} " +
                      $"attempted={FormatRate(attempted)}/s {FormatBytes(totalBytes)}/s" + perPlayer +
                      $" dropShare={dropShare.ToString("F1", CultureInfo.InvariantCulture)}% " +
                      $"enqueued={FormatRate(totalItems)}/s " +
                      $"delivered={FormatRate(deliveredItems)}/s batches={FormatRate(deliveredBatches)}/s " +
                      $"{FormatBytes(deliveredBytes)}/s statePkts={FormatRate(statePktRate)}/s " +
                      $"entsPerState={(statePktRate > 0 ? stateEntRate / statePktRate : 0).ToString("F1", CultureInfo.InvariantCulture)} " +
                      $"combatEvents={FormatRate(combatEventRate)}/s combatPkts={FormatRate(combatPktRate)}/s " +
                      $"merge={(combatPktRate > 0 ? combatEventRate / combatPktRate : 0).ToString("F1", CultureInfo.InvariantCulture)}x " +
                      $"drop={FormatRate(totalDrop)}/s throttle={FormatRate(totalThrottle)}/s");

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                double share = totalItems > 0 ? r.items * 100.0 / totalItems : 0;

                lines.Add($"[downlink.type] {NameOf(r.id)} " +
                          $"items={FormatRate(r.items)}/s bytes={FormatBytes(r.bytes)}/s " +
                          $"avg={(r.avgB >= 1024 ? (r.avgB / 1024).ToString("F1", CultureInfo.InvariantCulture) + "KB" : r.avgB.ToString("F0", CultureInfo.InvariantCulture) + "B")} " +
                          $"share={share.ToString("F1", CultureInfo.InvariantCulture)}% " +
                          $"drop={FormatRate(r.dropped)}/s throttle={FormatRate(r.throttled)}/s");
            }

            long wakeups = Interlocked.Read(ref _wakeups);
            long rounds = Interlocked.Read(ref _flushRounds);
            long slow = Interlocked.Read(ref _slowRounds);

            double wakeRate = (wakeups - _prevWakeups) / dt;
            double roundsPerWake = wakeups > _prevWakeups ? (rounds - _prevWakeupRounds) / (double)(wakeups - _prevWakeups) : 0;
            double roundAvgUs = (rounds - _prevWakeupRounds) > 0
                ? TicksToMs(Interlocked.Read(ref _roundTicks) - _prevRoundTicks) * 1000.0 / (rounds - _prevWakeupRounds)
                : 0;
            double slowShare = (rounds - _prevWakeupRounds) > 0
                ? (slow - _prevSlowRounds) * 100.0 / (rounds - _prevWakeupRounds)
                : 0;
            double sleepAvgMs = wakeups > _prevWakeups
                ? TicksToMs(Interlocked.Read(ref _sleepTicks) - _prevSleepTicks) / (wakeups - _prevWakeups)
                : 0;
            double workAvgMs = wakeups > _prevWakeups
                ? TicksToMs(Interlocked.Read(ref _workTicks) - _prevWorkTicks) / (wakeups - _prevWakeups)
                : 0;
            double idleShare = wakeups > _prevWakeups
                ? (Interlocked.Read(ref _idleWakeups) - _prevIdleWakeups) * 100.0 / (wakeups - _prevWakeups)
                : 0;

            _prevWakeups = wakeups;
            _prevWakeupRounds = rounds;
            _prevRoundTicks = Interlocked.Read(ref _roundTicks);
            _prevSlowRounds = slow;
            _prevSleepTicks = Interlocked.Read(ref _sleepTicks);
            _prevWorkTicks = Interlocked.Read(ref _workTicks);
            _prevIdleWakeups = Interlocked.Read(ref _idleWakeups);

            lines.Add($"[flusher] wakeups={FormatRate(wakeRate)}/s roundsPerWake={roundsPerWake.ToString("F1", CultureInfo.InvariantCulture)} " +
                      $"roundAvgUs={roundAvgUs.ToString("F0", CultureInfo.InvariantCulture)} " +
                      $"roundMaxMs={TicksToMs(Interlocked.Read(ref _roundMaxTicks)).ToString("F1", CultureInfo.InvariantCulture)} " +
                      $"slowRounds={slowShare.ToString("F1", CultureInfo.InvariantCulture)}% " +
                      $"sleepAvgMs={sleepAvgMs.ToString("F2", CultureInfo.InvariantCulture)} " +
                      $"workAvgMs={workAvgMs.ToString("F2", CultureInfo.InvariantCulture)} " +
                      $"idleWakeups={idleShare.ToString("F1", CultureInfo.InvariantCulture)}%");
        }

        foreach (var endpoint in _senders.Values)
            foreach (var sender in endpoint) lines.Add(sender.Snapshot());
        return lines;
    }

    private static string FormatRate(double v)
        => v >= 1_000_000 ? (v / 1_000_000).ToString("F2", CultureInfo.InvariantCulture) + "M"
         : v >= 1_000 ? (v / 1_000).ToString("F1", CultureInfo.InvariantCulture) + "k"
         : v.ToString("F0", CultureInfo.InvariantCulture);

    private static string FormatBytes(double v)
        => v >= 1024 * 1024 ? (v / (1024 * 1024)).ToString("F1", CultureInfo.InvariantCulture) + "MB"
         : v >= 1024 ? (v / 1024).ToString("F0", CultureInfo.InvariantCulture) + "KB"
         : v.ToString("F0", CultureInfo.InvariantCulture) + "B";

    private double AvgRpcMs()
    {
        long calls = Interlocked.Read(ref _rpcCalls);
        return calls <= 0 ? 0 : TicksToMs(Interlocked.Read(ref _rpcTicks)) / calls;
    }

    /// <summary>平均每个状态包带几个实体（= 视野密度的直接读数）。</summary>
    private double EntsPerState()
    {
        long pkts = Interlocked.Read(ref _statePackets);
        return pkts <= 0 ? 0 : Interlocked.Read(ref _stateEntities) / (double)pkts;
    }

    private double RoundAvgUs()
    {
        long rounds = Interlocked.Read(ref _flushRounds);
        return rounds <= 0 ? 0 : TicksToMs(Interlocked.Read(ref _roundTicks)) * 1000.0 / rounds;
    }

    private double SleepAvgMs()
    {
        long wakes = Interlocked.Read(ref _wakeups);
        return wakes <= 0 ? 0 : TicksToMs(Interlocked.Read(ref _sleepTicks)) / wakes;
    }

    private double WorkAvgMs()
    {
        long wakes = Interlocked.Read(ref _wakeups);
        return wakes <= 0 ? 0 : TicksToMs(Interlocked.Read(ref _workTicks)) / wakes;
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
        if (IsOffline(playerId)) return;
        if (!ShouldSend(playerId, msgId))
        {
            Interlocked.Increment(ref _throttled);
            Interlocked.Increment(ref StatOf(msgId).Throttled);
            return;
        }

        if (!TryReserveQueueSlot(playerId, msgId)) return;
        byte[] body = null;
        try { body = EncodeBody(msgId, msg); }
        finally
        {
            if (body == null) Interlocked.Decrement(ref _pending);
        }
        if (body == null)
        {
            RecoverEncodeFailure(playerId, msgId);
            Interlocked.Increment(ref _beforeQueueDrop);
            Interlocked.Increment(ref _dropped);
            Interlocked.Increment(ref StatOf(msgId).Dropped);
            return;
        }

        EnqueueEncoded(playerId, msgId, body);
    }

    /// <summary>
    /// 已经编码好的包体直接入队（状态包走手写编码器，见 <see cref="StatePacketWriter"/>）。
    /// </summary>
    private bool SendEncoded(long playerId, uint msgId, byte[] body, bool owned = false, int bodyLen = -1)
    {
        if (IsOffline(playerId))
        {
            if (owned) ReturnBody(body);
            return false;
        }
        if (!ShouldSend(playerId, msgId))
        {
            Interlocked.Increment(ref _throttled);
            Interlocked.Increment(ref StatOf(msgId).Throttled);
            if (owned) ReturnBody(body);
            return false;
        }

        if (!TryReserveQueueSlot(playerId, msgId))
        {
            if (owned) ReturnBody(body);
            return false;
        }

        EnqueueEncoded(playerId, msgId, body, owned, bodyLen);
        return true;
    }

    private void EnqueueEncoded(long playerId, uint msgId, byte[] body, bool owned = false, int bodyLen = -1)
    {
        int len = bodyLen > 0 ? bodyLen : body.Length;

        long queued = Interlocked.Add(ref _queuedBytes, len);
        _queue.Enqueue(new GatewayPushItem
        {
            PlayerId = playerId,
            SessionEpoch = _routes.TryGetValue(playerId, out var route) ? route.SessionEpoch : 0,
            MsgId = msgId,
            Body = body,
            BodyLen = len,
            ProbeStamp = DownlinkProbe.Stamp(),
            EnqueuedMs = Environment.TickCount64,
            Owned = owned,
        });
        StatEnqueue(StatOf(msgId), len);

        // 只有积压到"突发阈值"才提前叫醒；平时让 flusher 攒满合并窗口再切，批次才装得满。
        if (queued >= BurstWakeBytes) SignalFlusher();
    }

    // ================================================================
    //  body 池（状态包专用）
    //
    //  状态包是每玩家每 100ms 一个 `new byte[len]`：3000 人同屏时约 3 万次/秒、40MB/s，
    //  是场景进程 GC 的最大来源。按"精确长度"分桶回收（wire 是 protobuf，长度必须精确），
    //  发送完成/被丢弃时归还，能显著降低分配速率与 GC 暂停。
    // ================================================================

    private readonly ConcurrentDictionary<int, ConcurrentQueue<byte[]>> _bodyPool = new();
    private int _pooledBodies;
    private long _poolHit, _poolMiss;

    private const int MaxPooledBodies = 16384;

    /// <summary>状态包缓冲按 64B 分档：长度种类从数百降到几十，池命中率显著提高，平均浪费 ~32B。</summary>
    private static int BucketSize(int len) => (len + 63) & ~63;

    private byte[] RentBody(int bucket)
    {
        if (_bodyPool.TryGetValue(bucket, out var q) && q.TryDequeue(out var b))
        {
            Interlocked.Decrement(ref _pooledBodies);
            Interlocked.Increment(ref _poolHit);
            return b;
        }

        Interlocked.Increment(ref _poolMiss);
        return new byte[bucket];
    }

    private void ReturnBody(byte[] body)
    {
        if (body == null || body.Length == 0) return;
        if (Interlocked.Increment(ref _pooledBodies) > MaxPooledBodies)
        {
            Interlocked.Decrement(ref _pooledBodies);
            return;
        }

        _bodyPool.GetOrAdd(body.Length, _ => new ConcurrentQueue<byte[]>()).Enqueue(body);
    }

    /// <summary>叫醒 flusher。高频入队时最多只挂一个待处理信号，避免每次都 Release。</summary>
    private void SignalFlusher()
    {
        if (!_running) return;
        if (Interlocked.Exchange(ref _workPending, 1) == 0)
        {
            try { _workSignal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    public void Broadcast(IReadOnlyList<long> playerIds, uint msgId, IMessage msg)
    {
        if (playerIds == null || playerIds.Count == 0) return;

        // 广播只编码一次，多个玩家复用同一个 byte[]
        var body = EncodeBody(msgId, msg);
        if (body == null)
        {
            Interlocked.Add(ref _beforeQueueDrop, playerIds.Count);
            foreach (long playerId in playerIds) RecoverEncodeFailure(playerId, msgId);
            Interlocked.Add(ref _dropped, playerIds.Count);
            Interlocked.Add(ref StatOf(msgId).Dropped, playerIds.Count);
            return;
        }

        long enqueuedAt = Environment.TickCount64;
        var stat = StatOf(msgId);
        bool wake = false;

        for (int i = 0; i < playerIds.Count; i++)
        {
            if (IsOffline(playerIds[i])) continue;
            if (!ShouldSend(playerIds[i], msgId))
            {
                Interlocked.Increment(ref _throttled);
                Interlocked.Increment(ref stat.Throttled);
                continue;
            }

            if (!TryReserveQueueSlot(playerIds[i], msgId)) continue;

            wake |= Interlocked.Add(ref _queuedBytes, body.Length) >= BurstWakeBytes;
            _queue.Enqueue(new GatewayPushItem
            {
                PlayerId = playerIds[i],
                SessionEpoch = _routes.TryGetValue(playerIds[i], out var route) ? route.SessionEpoch : 0,
                MsgId = msgId,
                Body = body,
                ProbeStamp = DownlinkProbe.Stamp(),
                EnqueuedMs = enqueuedAt,
            });
            StatEnqueue(stat, body.Length);
        }

        if (wake) SignalFlusher();
    }

    public void ClearRoute(long playerId) => _routes.TryRemove(playerId, out _);

    public SceneBuffer CreateBuffer() => new SceneBuffer(this);


    /// <summary>
    /// 有界入队 + 水位背压：场景线程**绝不阻塞**。
    /// <para>
    /// 旧行为是"到 200k 上限才丢"，结果先死的是关键消息；
    /// 现在 50% 水位先丢可丢消息（记 <c>qDrop</c>），75% 水位才动关键消息（记 <c>criticalDrop</c>）。
    /// </para>
    /// </summary>
    private bool TryReserveQueueSlot(long playerId, uint msgId)
    {
        bool discardable = Msg.IsDiscardableDownlink(msgId);
        long limit = discardable ? PushQueuePolicy.HighWatermark : PushQueuePolicy.CriticalWatermark;
        while (true)
        {
            long pending = Interlocked.Read(ref _pending);
            if (pending >= limit) break;
            if (Interlocked.CompareExchange(ref _pending, pending + 1, pending) == pending) return true;
        }
        Interlocked.Increment(ref _beforeQueueDrop);

        // 50%~75%：只丢可丢消息，关键消息照常入队
        if (discardable)
        {
            Interlocked.Increment(ref _dropped);
            Interlocked.Increment(ref StatOf(msgId).Dropped);
            Interlocked.Increment(ref _droppedByWatermark);
            return false;
        }

        // 关键消息：75% 水位以下照常入队
        Interlocked.Increment(ref _watermarkCritical);
        if (_routes.TryGetValue(playerId, out var current)) RequestRecovery(playerId, current.SessionEpoch);

        Interlocked.Increment(ref _dropped);
        Interlocked.Increment(ref StatOf(msgId).Dropped);
        Interlocked.Increment(ref _criticalDropped);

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

    /// <summary>
    /// 该玩家当前的拥塞等级（0=正常 1=半速 2=四分之一速）。
    /// <para>
    /// 场景在 Stage 阶段用它做"按距离裁剪"：拥塞时远距离实体直接不再产生状态更新，
    /// 比等到编码完再整包丢弃更省 CPU/带宽，客户端体验也更好（近处仍然流畅）。
    /// </para>
    /// </summary>
    public byte CongestionLevel(long playerId)
        => _congested.TryGetValue(playerId, out var st) ? Volatile.Read(ref st.Level) : (byte)0;

    private byte[] EncodeBody(uint msgId, IMessage msg)
    {
        var _scratch = _encodeScratch ??= new byte[64 * 1024];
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

    /// <summary>一个 shard 正在攒的批次（跨轮复用，稳态零分配）。</summary>
    internal sealed class ShardBucket
    {
        public readonly List<GatewayPushItem> Items = new(512);
        public int Bytes;
        public long FirstTick;

        public void Clear()
        {
            Items.Clear();
            Bytes = 0;
        }
    }

    /// <summary>一个网关 endpoint 的 4 个 shard 桶。多网关时才会有多个。</summary>
    private sealed class EndpointBucket
    {
        public string Key;
        public string Host;
        public int Port;
        public EndpointSender[] Senders;
        public readonly ShardBucket[] Shards = new ShardBucket[SenderShards];

        public EndpointBucket()
        {
            for (int i = 0; i < Shards.Length; i++) Shards[i] = new ShardBucket();
        }
    }

    private readonly Dictionary<string, EndpointBucket> _roundBuckets = new(StringComparer.Ordinal);
    private readonly List<EndpointBucket> _bucketList = new();

    private void Loop()
    {
        while (_running)
        {
            try
            {
                // 计时：这一轮唤醒"等了多少 / 干了多少"。
                long wakeStart = Stopwatch.GetTimestamp();
                long allocStart = GC.GetAllocatedBytesForCurrentThread();

                // 合并窗口：先攒 BatchWindowMs 再切，否则"入队就切"会把每批切到只有几 KB。
                // 实测教训：纯信号唤醒（每来一条就切）→ batchKB 3.3、batches 3.4k/s、sqDrop 13 万。
                // 只有积压超过 BurstWakeBytes 时才由生产者提前叫醒（见 SignalFlusher 的调用点）。
                _workSignal.Wait(BatchWindowMs);
                Interlocked.Exchange(ref _workPending, 0);
                long sleptTicks = Stopwatch.GetTimestamp() - wakeStart;

                // 一次唤醒把队列抽干（最多 32 轮，每轮每 shard 各 56KB），
                // 这样吞吐只受生产速率限制，不再受"每 16ms 只准发几批"限制。
                int rounds = 0;
                while (rounds < MaxFlushRounds && !_queue.IsEmpty)
                {
                    if (!DrainRound()) break;
                    rounds++;
                }

                FlushTails(true);
                long workTicks = Stopwatch.GetTimestamp() - wakeStart - sleptTicks;

                Interlocked.Increment(ref _wakeups);
                Interlocked.Add(ref _wakeupRounds, rounds);
                if (rounds == 0) Interlocked.Increment(ref _idleWakeups);
                Interlocked.Add(ref _sleepTicks, sleptTicks);
                Interlocked.Add(ref _workTicks, workTicks > 0 ? workTicks : 0);
                if (sleptTicks > Interlocked.Read(ref _sleepMaxTicks))
                    Interlocked.Exchange(ref _sleepMaxTicks, sleptTicks);

                Interlocked.Add(ref Metrics.AllocFlusherThread,
                    GC.GetAllocatedBytesForCurrentThread() - allocStart);
            }
            catch (Exception ex) { Log.Warn($"[scene-downlink] flush failed: {ex.Message}"); }
        }
    }

    /// <summary>
    /// 切一轮并投递：每个 shard 各自装到 56KB 满预算，装不下就先发一批再继续装。
    /// 返回 false 表示这一轮完全没东西可切（队列空或全被丢）。
    /// </summary>
    private bool DrainRound()
    {
        if (_queue.IsEmpty) return false;

        long roundStart = Stopwatch.GetTimestamp();

        int totalItems = 0;
        int totalBytes = 0;
        int mask = SenderShards - 1;

        while (totalItems < RoundItemCap && totalBytes < RoundByteCap && _queue.TryDequeue(out var it))
        {
            Interlocked.Add(ref _queuedBytes, -ItemLen(it));

            if (it.Body == null)
            {
                Interlocked.Increment(ref _invalidItems);
                DropItem(it, true);
                continue;
            }

            int itemBytes = PushBatchBudget.ItemBytes(it.Body.Length);

            string key = "";
            string host = null;
            int port = 0;
            _routes.TryGetValue(it.PlayerId, out var route);
            if (it.SessionEpoch != (route?.SessionEpoch ?? 0) || (route != null && Volatile.Read(ref route.Stopped) != 0))
            {
                Interlocked.Increment(ref _stale);
                DropItem(it, false);
                continue;
            }
            if (route != null)
            {
                key = route.Key;
                host = route.Host;
                port = route.Port;
            }

            var bucket = GetBucket(key, host, port);
            int shardIndex = (int)(it.PlayerId & mask);
            var shard = bucket.Shards[shardIndex];

            // 这一片满了：先发出去（同一 shard 的批次顺序入队，玩家级顺序不变），再继续装
            if (shard.Items.Count > 0
                && (shard.Items.Count >= MaxBatch
                    || shard.Bytes + itemBytes > PushBatchBudget.MaxBatchBytes))
            {
                FlushBucket(bucket, shardIndex);
            }

            // 单条就超过整个批次预算：单独成批并在周期日志汇总
            if (shard.Items.Count == 0 && itemBytes > PushBatchBudget.MaxBatchBytes)
                Interlocked.Increment(ref _oversizeItems);

            if (shard.Items.Count == 0) shard.FirstTick = Stopwatch.GetTimestamp();
            shard.Items.Add(it);
            shard.Bytes += itemBytes;
            totalItems++;
            totalBytes += itemBytes;
        }

        FlushTails(!_mergeRounds || _queue.IsEmpty);

        long roundTicks = Stopwatch.GetTimestamp() - roundStart;
        Interlocked.Add(ref _roundTicks, roundTicks);
        if (roundTicks > Interlocked.Read(ref _roundMaxTicks))
            Interlocked.Exchange(ref _roundMaxTicks, roundTicks);
        if (roundTicks > SlowRoundTicks) Interlocked.Increment(ref _slowRounds);

        Interlocked.Increment(ref _flushRounds);
        return totalItems > 0;
    }

    // 仅合并同一次唤醒中相邻轮次的尾批。空闲、关停和预算耗尽时立即提交。
    private readonly bool _mergeRounds = Environment.GetEnvironmentVariable("MMO_SCENE_PUSH_MERGE") != "0";
    private void FlushTails(bool force)
    {
        long now = Stopwatch.GetTimestamp();
        foreach (var bucket in _bucketList)
            for (int i = 0; i < bucket.Shards.Length; i++)
            {
                var shard = bucket.Shards[i];
                if (shard.Items.Count != 0 && (force || now - shard.FirstTick >= SlowRoundTicks
                    || shard.Bytes >= PushBatchBudget.MaxBatchBytes || shard.Items.Count >= MaxBatch))
                    FlushBucket(bucket, i);
            }
    }

    private EndpointBucket GetBucket(string key, string host, int port)
    {
        if (_roundBuckets.TryGetValue(key, out var bucket)) return bucket;

        bucket = new EndpointBucket { Key = key, Host = host, Port = port };
        bucket.Senders = GetSenders(key, host, port);
        _roundBuckets[key] = bucket;
        _bucketList.Add(bucket);
        return bucket;
    }

    /// <summary>把一个 shard 桶投递到发送队列。**不等待网络**；发送队列满则丢弃该批并计数。</summary>
    private void FlushBucket(EndpointBucket bucket, int shardIndex)
    {
        var shard = bucket.Shards[shardIndex];
        int count = shard.Items.Count;
        if (count == 0) return;

        var sender = bucket.Senders[shardIndex];
        OfferBatch(sender.Queue, shard);
        shard.Clear();
    }

    /// <summary>按 endpoint key 取发送分片；key 为空表示走默认服务名（单网关/兼容路径）。</summary>
    private EndpointSender[] GetSenders(string key, string host, int port)
    {
        return _senders.GetOrAdd(key, _ =>
        {
            var arr = new EndpointSender[SenderShards];
            // 共享地址的四片默认共用连接。显式分流时，固定分片与连接的对应关系，不能轮询选连接。
            bool split = !string.IsNullOrEmpty(host) && port is > 0 and <= 65535 &&
                Environment.GetEnvironmentVariable("MMO_SCENE_PUSH_CONNECTIONS") == "4";
            for (int i = 0; i < arr.Length; i++)
            {
                var client = split ? RpcClient.ForPushShard(host, port, i)
                    : string.IsNullOrEmpty(host) ? RpcClient.For("gatewayrpc")
                    : RpcClient.ForEndpoint("gatewayrpc", host, port);
                arr[i] = new EndpointSender(string.IsNullOrEmpty(key) ? "" : key + "#" + i, client, split, SendBatchAsync);
            }
            return arr;
        });
    }

    // ================================================================
    //  每分片一个发送任务
    // ================================================================

    private sealed class EndpointSender
    {
        public readonly SendQueue Queue = new();
        public readonly WindowLatency QueueTime = new(), RoundTrip = new(), Resume = new();
        private readonly WindowLatency _encode = new(), _connect = new(), _sendLock = new(), _write = new(),
            _response = new(), _decode = new(), _continuation = new(), _lane = new(), _handle = new(), _replyGate = new();
        public long Started, Completed, ExpiredBatches;

        public void Record(SendQueue.Work w, RpcEnvelope ack)
        {
            if (w.Written == 0 || w.Decoded == 0) return;
            _encode.Observe(w.Encoded - w.Started);
            _connect.Observe(w.BeforeLock - w.Encoded);
            _sendLock.Observe(w.Acquired - w.BeforeLock);
            _write.Observe(w.Written - w.Acquired);
            _response.Observe(w.Read - w.Written);
            _decode.Observe(w.Decoded - w.Read);
            _continuation.Observe(w.Resumed - w.Decoded);
            _lane.ObserveUs(ack.PushQueueUs);
            _handle.ObserveUs(ack.PushHandleUs);
            _replyGate.ObserveUs(ack.PushReplyGateUs);
        }
        public string Snapshot() => $"[downlink.shard] key={Key} continuous={_continuous} window={(_continuous && _pipeline ? 2 : 1)} connections={(_split ? SenderShards : 1)} {Queue.Stats()} started={Started} completed={Completed} expiredBatches={ExpiredBatches} " +
            $"inflight={Started - Completed} queueP99Us={QueueTime.P99()} rpcP99Us={RoundTrip.P99()} resumeP99Us={Resume.P99()} " +
            $"encodeP99Us={_encode.P99()} connectP99Us={_connect.P99()} sendLockP99Us={_sendLock.P99()} writeP99Us={_write.P99()} " +
            $"responseP99Us={_response.P99()} decodeP99Us={_decode.P99()} continuationP99Us={_continuation.P99()} " +
            $"laneP99Us={_lane.P99()} handleP99Us={_handle.P99()} replyGateP99Us={_replyGate.P99()}";
        private readonly Thread _thread;
        private readonly Func<EndpointSender, SendQueue.Work, Task> _send;

        public string Key { get; }
        public RpcClient Client { get; }
        private readonly bool _split;

        public EndpointSender(string key, RpcClient client, bool split, Func<EndpointSender, SendQueue.Work, Task> send)
        {
            Key = key;
            Client = client;
            _split = split;
            _send = send;

            // 用独立线程而不是 Task.Run：场景的 EnterScene 同步等待会打满线程池，
            // 发送任务一旦排在线程池里就会被饿死（实测只发出 75 批）。

            _thread = new Thread(Run) { Name = "scene-send-" + key, IsBackground = true };
            _thread.Start();
        }

        private readonly bool _pipeline = Environment.GetEnvironmentVariable("MMO_SCENE_PUSH_WINDOW") == "2";

        // 同片最多两个在途批。从完整帧写出或失败结算起才允许下一批进入 RPC，
        // 不能靠 Task 的创建顺序或 SemaphoreSlim 的唤醒顺序保证消息有序。
        private async Task PipelineAsync(SendQueue.Work work)
        {
            Task previous = null;
            SendQueue.Work priorWork = null;
            try
            {
                do
                {
                    work.EnableWriteSignal();
                    var current = StartSend(work);
                    await work.WriteFinished.ConfigureAwait(false);
                    if (previous != null)
                    {
                        bool waiting = !previous.IsCompleted;
                        await previous.ConfigureAwait(false);
                        // 写入后才开始等上一批，仅在确实挂起时计入恢复耗时。
                        if (waiting) Resume.Observe(Stopwatch.GetTimestamp() - priorWork.CompletedAt);
                    }
                    previous = current;
                    priorWork = work;
                } while ((work = Queue.Take(false)) != null);
            }
            finally
            {
                if (previous != null) await previous.ConfigureAwait(false);
            }
        }

        private readonly bool _continuous = Environment.GetEnvironmentVariable("MMO_SCENE_PUSH_DRAIN") != "0";

        private Task StartSend(SendQueue.Work work)
        {
            QueueTime.Observe(Stopwatch.GetTimestamp() - work.Enqueued);
            long start = GC.GetAllocatedBytesForCurrentThread();
            var pending = _send(this, work);
            Interlocked.Add(ref Metrics.AllocSenderThread, GC.GetAllocatedBytesForCurrentThread() - start);
            return pending;
        }

        // 空闲时由专用线程等信号，队列繁忙时续体直接取下一批。只有一个消费者。
        private async Task DrainAsync(SendQueue.Work work)
        {
            do
            {
                await StartSend(work).ConfigureAwait(false);
                Resume.Observe(Stopwatch.GetTimestamp() - work.CompletedAt);
            } while ((work = Queue.Take(false)) != null);
        }

        private void Run()
        {
            while (Queue.Take(true) is { } work)
            {
                try
                {
                    if (_continuous && _pipeline) PipelineAsync(work).GetAwaiter().GetResult();
                    else if (_continuous) DrainAsync(work).GetAwaiter().GetResult();
                    else
                    {
                        StartSend(work).GetAwaiter().GetResult();
                        Resume.Observe(Stopwatch.GetTimestamp() - work.CompletedAt);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"[scene-downlink] sender {Key} failed", ex);
                }
            }
        }

        public void Complete() => Queue.Complete();

        public void WaitDrain(int ms)
        {
            try { _thread.Join(ms); } catch { }
        }
    }

    /// <summary>异步发送一批。所有出口（成功/失败/异常）都必须结算 _pending 和队列深度。</summary>
    private async Task SendBatchAsync(EndpointSender sender, SendQueue.Work work)
    {
        var batch = work.Materialize();
        if (sender.Queue.MaxAgeMs > 0) ExpireStates(sender.Queue, batch, Environment.TickCount64);
        int count = batch.Items.Length;
        if (count == 0)
        {
            Interlocked.Decrement(ref _senderQueueDepth);
            Interlocked.Increment(ref sender.ExpiredBatches);
            work.CompletedAt = Stopwatch.GetTimestamp();
            work.FinishWrite();
            return;
        }

        int batchBytes = 0;
        for (int i = 0; i < batch.Items.Length; i++)
            batchBytes += PushBatchBudget.ItemBytes(batch.Items[i].Body.Length);

        Interlocked.Increment(ref _sentBatchCount);
        Interlocked.Add(ref _batchBytesTotal, batchBytes);
        if (batchBytes > Interlocked.Read(ref _batchBytesMax))
            Interlocked.Exchange(ref _batchBytesMax, batchBytes);
        Interlocked.Increment(ref sender.Started);
        long t0 = Stopwatch.GetTimestamp();

        try
        {
            // 推流使用空 OpId、禁用幂等重试，回包超时不重发整批。
            var resp = await sender.Client
                .PushAsync(batch, PushTimeoutMs, work)
                .ConfigureAwait(false);

            sender.Record(work, resp);
            ApplyReceipt(batch.Items, resp, work.WriteAttempted);
        }
        catch (Exception)
        {
            FailedPush(batch.Items, 502, work.WriteAttempted);
        }
        finally
        {
            Interlocked.Add(ref _pending, -count);
            Interlocked.Decrement(ref _senderQueueDepth);

            // 状态包 body 是池化的：发送完成（成功或失败）后归还。
            for (int i = 0; i < count; i++)
                if (batch.Items[i].Owned) ReturnBody(batch.Items[i].Body);

            long dt = Stopwatch.GetTimestamp() - t0;
            sender.RoundTrip.Observe(dt);
            Interlocked.Increment(ref sender.Completed);
            Interlocked.Increment(ref _rpcCalls);
            Interlocked.Add(ref _rpcTicks, dt);
            if (dt > Interlocked.Read(ref _rpcMaxTicks)) Interlocked.Exchange(ref _rpcMaxTicks, dt);
            work.CompletedAt = Stopwatch.GetTimestamp();
            work.FinishWrite(); // 编码、建连、写入失败也要释放窗口。
        }
    }

    /// <summary>一条推送的真实 payload 长度（Body 可能是按 64B 分档租来的更大缓冲）。</summary>
    private static int ItemLen(in GatewayPushItem it)
        => it.BodyLen > 0 ? it.BodyLen : (it.Body?.Length ?? 0);

    public void Dispose()
    {
        _running = false;

        // 叫醒可能在等待的 flusher，让它尽快看到 _running = false
        try { _workSignal.Release(); } catch (SemaphoreFullException) { }

        // 1) 先停生产者（flusher），避免它在 Complete 之后继续投递
        _flusher?.Join();

        // 2) 把一级队列剩余条目投递出去
        try
        {
            while (!_queue.IsEmpty) DrainRound();
            FlushTails(true);
        }
        catch { }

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
        _recoveries.Writer.TryComplete();
        _recoveryTask?.Wait(Math.Max(0, deadline - Environment.TickCount));
    }
}
