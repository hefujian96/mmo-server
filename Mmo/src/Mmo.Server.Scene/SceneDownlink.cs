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

    /// <summary>
    /// 玩家 → 待聚合的实体状态。
    /// <para>
    /// **多线共享**：SceneHost 把同一个 downlink 注入所有 lane，多个 looper 会并发调 Stage*/Flush*。
    /// 但玩家天然按场景分区（一个玩家只属于一条线），所以：
    /// ① 容器用并发字典（只需要"字典本身"线程安全）；
    /// ② 每个 PlayerOutbox / 裁剪缓冲 / 编码数组只被所属线的 looper 触碰。
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<long, PlayerOutbox> _outbox = new();

    /// <summary>裁剪用的临时列表（每个 looper 线程各一份）。</summary>
    [ThreadStatic] private static List<long> _pruneBufTls;
    private static List<long> PruneBuf => _pruneBufTls ??= new List<long>(64);

    /// <summary>状态包手写编码用的临时长度数组（每个 looper 线程各一份）。</summary>
    [ThreadStatic] private static int[] _stateSizeBufTls;

    /// <summary>兜底裁剪的时间戳/奇偶（每线程各一份，避免多线互相干扰）。</summary>
    [ThreadStatic] private static long _lastPruneMsTls;
    [ThreadStatic] private static int _pruneParityTls;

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
    /// <summary>
    /// 玩家 → 回推地址。Key 在 <see cref="SetRoute"/> 时算好一次，
    /// 热路径只做一次字典查表 + 引用拷贝，不再每个 item 拼一次字符串。
    /// </summary>
    private sealed class RouteInfo
    {
        public string Host;
        public int Port;
        public string Key;
    }

    private readonly ConcurrentDictionary<long, RouteInfo> _routes = new();

    /// <summary>host:port → 发送分片。空 key 表示按服务名（单网关/兼容路径）。</summary>
    private readonly ConcurrentDictionary<string, EndpointSender[]> _senders = new();

    private long _throttled;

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

        _routes[playerId] = new RouteInfo { Host = host, Port = port, Key = host + ":" + port };
    }

    public string Stats =>
        $"pending={Interlocked.Read(ref _pending)} queuedKB={Interlocked.Read(ref _queuedBytes) >> 10} " +
        $"sendQ={Interlocked.Read(ref _senderQueueDepth)} " +
        $"qDrop={Interlocked.Read(ref _droppedByWatermark)} sqDrop={Interlocked.Read(ref _droppedBySenderQueue)} " +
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
            double totalItems = 0, totalBytes = 0, totalDrop = 0, totalThrottle = 0;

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
                totalDrop += dDrop;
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

            // 生产 = 入队 + 被丢。队列满时 TryReserveQueueSlot 直接丢，不会进 Enqueued，
            // 只看 enqueued 会把"生产"低估一半以上（1200 人时实测 39k vs 71k）。
            double attempted = totalItems + totalDrop;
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
        if (!ShouldSend(playerId, msgId))
        {
            Interlocked.Increment(ref _throttled);
            Interlocked.Increment(ref StatOf(msgId).Throttled);
            return;
        }

        if (!TryReserveQueueSlot(msgId)) return;

        var body = EncodeBody(msgId, msg);
        if (body == null)
        {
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
        if (!ShouldSend(playerId, msgId))
        {
            Interlocked.Increment(ref _throttled);
            Interlocked.Increment(ref StatOf(msgId).Throttled);
            if (owned) ReturnBody(body);
            return false;
        }

        if (!TryReserveQueueSlot(msgId))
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

        _queue.Enqueue(new GatewayPushItem
        {
            PlayerId = playerId,
            MsgId = msgId,
            Body = body,
            BodyLen = len,
            EnqueuedMs = Environment.TickCount64,
            Owned = owned,
        });
        Interlocked.Increment(ref _pending);
        StatEnqueue(StatOf(msgId), len);

        // 只有积压到"突发阈值"才提前叫醒；平时让 flusher 攒满合并窗口再切，批次才装得满。
        if (Interlocked.Add(ref _queuedBytes, len) >= BurstWakeBytes) SignalFlusher();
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
            Interlocked.Add(ref _dropped, playerIds.Count);
            Interlocked.Add(ref StatOf(msgId).Dropped, playerIds.Count);
            return;
        }

        long enqueuedAt = Environment.TickCount64;
        var stat = StatOf(msgId);
        long addedBytes = 0;

        for (int i = 0; i < playerIds.Count; i++)
        {
            if (!ShouldSend(playerIds[i], msgId))
            {
                Interlocked.Increment(ref _throttled);
                Interlocked.Increment(ref stat.Throttled);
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
            StatEnqueue(stat, body.Length);
            addedBytes += body.Length;
        }

        if (addedBytes <= 0) return;

        // 同 Send：只有积压到突发阈值才提前叫醒
        if (Interlocked.Add(ref _queuedBytes, addedBytes) >= BurstWakeBytes) SignalFlusher();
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
        st.Dir = (int)(dir * 100f);
        // 用 OR 而不是赋值：同一周期里可能已经 Stage 过 HP，不能把标志位覆盖掉。
        st.Flags |= (byte)EntityStateFlags.Moved;
    }

    /// <summary>
    /// 把某个玩家的 HP 变化暂存给观察者。
    /// <para>
    /// 战斗伤害事件现在只发给 20 米内的玩家（见 <c>WorldScene.CombatNoticeRadius</c>），
    /// 血条必须走这条 10Hz 的状态包，否则 20 米外的观察者血条会一直停在旧值。
    /// </para>
    /// </summary>
    public void StageHp(long playerId, long worldId, int hp)
    {
        var st = MarkDirty(playerId, worldId);
        st.Hp = hp;
        st.Flags |= (byte)EntityStateFlags.Hp;
    }

    /// <summary>暂存怪物状态（位置/HP/AI/目标）。</summary>
    public void StageMonster(long playerId, long worldId, float x, float z, float dir,
                             int hp, byte aiState, long targetWorldId)
    {
        var st = MarkDirty(playerId, worldId);
        st.Xcm = (int)(x * 100f);
        st.Zcm = (int)(z * 100f);
        st.Dir = (int)(dir * 100f);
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
        if (_outbox.Count == 0)
        {
            _statOutboxEntries = 0;
            return;
        }

        long now = Environment.TickCount64;
        if (now - _lastPruneMsTls >= 5_000)
            PruneOutbox(now);

        foreach (var kv in _outbox)
        {
            var box = kv.Value;
            if (box.Dirty.Count == 0) continue;

            // 复用每个玩家的缓冲数组，不再每包 new EntityState[]
            int count = box.Dirty.Count;
            var states = box.EnsureBuffer(count);
            for (int i = 0; i < count; i++) states[i] = box.Dirty[i];

            // 手写编码（protobuf-net 在这个包上约 30µs，手写 3~5µs）。
            // 状态包是下行编码的大头：1800 人时占场景帧 28%。
            // 先量长度 → 从池里租恰好大小的缓冲 → 直接编码进去（避免每包 new byte[]）。
            ref int[] sizeBuf = ref _stateSizeBufTls;
            int bodyLen = StatePacketWriter.Measure(states, count, serverTick, ref sizeBuf);
            var body = RentBody(BucketSize(bodyLen));

            if (StatePacketWriter.Write(states, count, serverTick, ref sizeBuf, body) != bodyLen)
            {
                ReturnBody(body);
                Interlocked.Increment(ref _encodeFailed);
                continue;
            }

            // 统计"真正入队"的包；被水位丢掉的不要算进 statePkts（否则监控会虚高）
            if (SendEncoded(kv.Key, Msg.ResEntityStates, body, owned: true, bodyLen: bodyLen))
            {
                Interlocked.Increment(ref _statePackets);
                Interlocked.Add(ref _stateEntities, count);
                if (count > Interlocked.Read(ref _stateEntsMax))
                    Interlocked.Exchange(ref _stateEntsMax, count);
            }

            for (int i = 0; i < box.Dirty.Count; i++) box.Dirty[i].Flags = 0;
            box.Dirty.Clear();
        }

        // 快照给日志线程用（统计只读，不能在日志线程遍历 _outbox）
        _statOutboxEntries = OutboxEntries();
    }

    // ================================================================
    //  战斗事件批量通道（场景线程独占）
    //
    //  旧做法：一个伤害事件 → BroadcastAround → 3×3 格内每个玩家一条 ResDamage。
    //  1200 人 × 80 观察者 = 一个事件 80 条；群战 10 个事件/秒就是 800 条/秒。
    //
    //  新做法：事件先按观察者暂存，100ms 边界每个观察者合并成一条 ResCombatBatch。
    //  条数从 O(事件×观察者) 降到 O(有事件的观察者)。
    // ================================================================

    /// <summary>单个玩家一个窗口最多带几条战斗事件，防止极端群战把单包撑爆。</summary>
    private const int MaxCombatEventsPerFlush = 64;

    private readonly ConcurrentDictionary<long, List<CombatEventWire>> _combatBox = new();

    private long _combatEvents;
    private long _combatPkts;

    /// <summary>单包事件数超上限被丢掉的战斗事件数（极端群战才会触发）。</summary>
    private long _combatDropped;

    /// <summary>暂存一条战斗事件给某个观察者。场景线程独占，不编码、不入队。</summary>
    public void StageCombat(long playerId, CombatEventWire wire)
    {
        var list = _combatBox.GetOrAdd(playerId, static _ => new List<CombatEventWire>(8));

        if (list.Count >= MaxCombatEventsPerFlush)
        {
            Interlocked.Increment(ref _combatDropped);   // 超了丢，下一窗口会补；但必须可见
            return;
        }

        list.Add(wire);
    }

    /// <summary>聚合边界：每个观察者一条 <see cref="ResCombatBatch"/>，发完清空复用。</summary>
    public void FlushCombat()
    {
        if (_combatBox.Count == 0) return;

        foreach (var kv in _combatBox)
        {
            var list = kv.Value;
            if (list.Count == 0) continue;

            Send(kv.Key, Msg.ResCombatBatch, new ResCombatBatch { Events = list.ToArray() });

            Interlocked.Add(ref _combatEvents, list.Count);
            Interlocked.Increment(ref _combatPkts);
            list.Clear();
        }
    }

    /// <summary>玩家离开场景：丢弃他的 outbox。</summary>
    public void ClearPlayer(long playerId)
    {
        _outbox.TryRemove(playerId, out _);
        _combatBox.TryRemove(playerId, out _);
    }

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

    /// <summary>
    /// outbox 条目总数（遍历并发字典是安全的快照语义）。
    /// 日志线程读的是 <see cref="_statOutboxEntries"/>（<see cref="FlushStates"/> 每 100ms 刷新）。
    /// </summary>
    private int OutboxEntries()
    {
        int n = 0;
        foreach (var box in _outbox.Values) n += box.States.Count;
        return n;
    }

    /// <summary>单个玩家 outbox 超过上限时，优先淘汰不在 dirty 里的最旧条目。</summary>
    private void TrimOutbox(PlayerOutbox box)
    {
        var pruneBuf = PruneBuf;
        pruneBuf.Clear();
        for (int s = 0; s < box.States.SlotCount; s++)
        {
            if (box.States.Count - pruneBuf.Count <= MaxOutboxStates) break;
            if (!box.States.TryGetSlot(s, out long key, out var st)) continue;
            if (st.Flags == 0) pruneBuf.Add(key);
        }

        for (int i = 0; i < pruneBuf.Count; i++)
            box.States.Remove(pruneBuf[i]);
    }

    /// <summary>
    /// 兜底清理：10 秒没被 Stage 过、且不在本周期 dirty 里的实体，从 outbox 删除。
    /// <para>正常路径由 ForgetState 在"离开视野"时即时删除；这里防的是漏网的 worldId。</para>
    /// </summary>
    private void PruneOutbox(long now)
    {
        long cutoff = now - 10_000;

        // 分片：每次只扫一半玩家（全量约 10 秒覆盖一次），避免 5 秒一次的全表遍历尖峰
        int parity = _pruneParityTls ^= 1;

        var pruneBuf = PruneBuf;

        foreach (var kv in _outbox)
        {
            if ((int)(kv.Key & 1) != parity) continue;

            var box = kv.Value;
            if (box.States.Count == 0) continue;

            pruneBuf.Clear();
            for (int s = 0; s < box.States.SlotCount; s++)
            {
                if (!box.States.TryGetSlot(s, out long key, out var st)) continue;
                if (st.Flags == 0 && st.LastTouchedMs < cutoff) pruneBuf.Add(key);
            }

            for (int i = 0; i < pruneBuf.Count; i++)
                box.States.Remove(pruneBuf[i]);
        }

        _lastPruneMsTls = now;
    }

    /// <summary>清除回推路由（玩家离开/超时）。</summary>
    public void ClearRoute(long playerId) => _routes.TryRemove(playerId, out _);

    private EntityState MarkDirty(long playerId, long worldId)
    {
        var box = _outbox.GetOrAdd(playerId, static _ => new PlayerOutbox());

        if (!box.States.TryGetValue(worldId, out var st))
        {
            // 注意：WorldId 必须为正（0 是哈希表的空槽标记），场景的 WorldId 从 1000001 起
            st = new EntityState { WorldId = worldId };
            box.States.Set(worldId, st);

            // 滞回：超上限 + slack 才裁一次（一次裁到上限），避免密集场景下 O(n²)
            if (box.States.Count > MaxOutboxStates + OutboxTrimSlack) TrimOutbox(box);
        }

        if (st.Flags == 0) box.Dirty.Add(st);   // 每周期只入 dirty 一次
        st.LastTouchedMs = Environment.TickCount64;
        return st;
    }

    private sealed class PlayerOutbox
    {
        /// <summary>
        /// WorldId → 状态对象（跨周期复用，避免每帧 new）。
        /// <para>
        /// 用扁平开放寻址表而不是 Dictionary：每个玩家一张 ~100~300 条的小表，
        /// 但 StageMove 每秒要查几十万次，Dictionary 的"桶数组+条目数组"两次随机跳转
        /// 在这个热路径上明显更贵。
        /// </para>
        /// </summary>
        public readonly LongObjectMap<EntityState> States = new(256);

        /// <summary>本周期有变化的实体（Flags != 0）。</summary>
        public readonly List<EntityState> Dirty = new();

        /// <summary>状态包编码用的复用数组（按需增长，不再每包 new）。</summary>
        public EntityState[] Buffer = Array.Empty<EntityState>();

        public EntityState[] EnsureBuffer(int count)
        {
            if (Buffer.Length < count)
            {
                int cap = Math.Max(16, Buffer.Length);
                while (cap < count) cap <<= 1;
                Buffer = new EntityState[cap];
            }
            return Buffer;
        }

    }

    /// <summary>
    /// 有界入队 + 水位背压：场景线程**绝不阻塞**。
    /// <para>
    /// 旧行为是"到 200k 上限才丢"，结果先死的是关键消息；
    /// 现在 50% 水位先丢可丢消息（记 <c>qDrop</c>），75% 水位才动关键消息（记 <c>criticalDrop</c>）。
    /// </para>
    /// </summary>
    private bool TryReserveQueueSlot(uint msgId)
    {
        long pending = Interlocked.Read(ref _pending);
        if (pending < PushQueuePolicy.HighWatermark) return true;

        bool discardable = Msg.IsDiscardableDownlink(msgId);

        // 50%~75%：只丢可丢消息，关键消息照常入队
        if (discardable)
        {
            Interlocked.Increment(ref _dropped);
            Interlocked.Increment(ref StatOf(msgId).Dropped);
            long n = Interlocked.Increment(ref _droppedByWatermark);
            if ((n & 8191) == 1)
                Log.Warn($"[scene-downlink] 一级队列到 50% 水位（{pending}/{PushQueuePolicy.MaxQueuedItems}），开始丢弃可丢消息，累计 {n} 条");
            return false;
        }

        // 关键消息：75% 水位以下照常入队
        if (pending < PushQueuePolicy.CriticalWatermark) return true;

        Interlocked.Increment(ref _dropped);
        Interlocked.Increment(ref StatOf(msgId).Dropped);
        long c = Interlocked.Increment(ref _criticalDropped);
        if ((c & 1023) == 1)
            Log.Error($"[scene-downlink] 一级队列到 75% 水位（{pending}/{PushQueuePolicy.MaxQueuedItems}），关键消息开始丢弃，累计 {c} 条");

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
    private sealed class ShardBucket
    {
        public readonly List<GatewayPushItem> Items = new(512);
        public int Bytes;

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
        ResetBuckets();

        int totalItems = 0;
        int totalBytes = 0;
        int mask = SenderShards - 1;

        while (totalItems < RoundItemCap && totalBytes < RoundByteCap && _queue.TryDequeue(out var it))
        {
            Interlocked.Add(ref _queuedBytes, -ItemLen(it));

            if (it.Body == null)
            {
                Interlocked.Decrement(ref _pending);
                Interlocked.Increment(ref _dropped);
                Interlocked.Increment(ref StatOf(it.MsgId).Dropped);
                continue;
            }

            int itemBytes = PushBatchBudget.ItemBytes(it.Body.Length);

            string key = "";
            string host = null;
            int port = 0;
            if (_routes.TryGetValue(it.PlayerId, out var route))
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

            // 单条就超过整个批次预算：单独成批并告警（否则会永远卡住队列）
            if (shard.Items.Count == 0 && itemBytes > PushBatchBudget.MaxBatchBytes)
            {
                Interlocked.Increment(ref _oversizeItems);
                Log.Warn($"[scene-downlink] 单条推送 {itemBytes}B 超过批次预算，单独成批 pid={it.PlayerId} msg=0x{it.MsgId:X8}");
            }

            shard.Items.Add(it);
            shard.Bytes += itemBytes;
            totalItems++;
            totalBytes += itemBytes;
        }

        // 收尾：把没装满的桶也发掉
        for (int i = 0; i < _bucketList.Count; i++)
        {
            var b = _bucketList[i];
            for (int s = 0; s < b.Shards.Length; s++)
            {
                if (b.Shards[s].Items.Count > 0) FlushBucket(b, s);
            }
        }

        long roundTicks = Stopwatch.GetTimestamp() - roundStart;
        Interlocked.Add(ref _roundTicks, roundTicks);
        if (roundTicks > Interlocked.Read(ref _roundMaxTicks))
            Interlocked.Exchange(ref _roundMaxTicks, roundTicks);
        if (roundTicks > SlowRoundTicks) Interlocked.Increment(ref _slowRounds);

        Interlocked.Increment(ref _flushRounds);
        return totalItems > 0;
    }

    private void ResetBuckets()
    {
        for (int i = 0; i < _bucketList.Count; i++)
        {
            var b = _bucketList[i];
            for (int s = 0; s < b.Shards.Length; s++) b.Shards[s].Clear();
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
        var batch = new GatewayPushBatch { Items = shard.Items.ToArray() };
        int batchBytes = shard.Bytes;

        Interlocked.Increment(ref _sentBatchCount);
        Interlocked.Add(ref _batchBytesTotal, batchBytes);
        if (batchBytes > Interlocked.Read(ref _batchBytesMax))
            Interlocked.Exchange(ref _batchBytesMax, batchBytes);

        if (sender.TryEnqueue(batch))
        {
            Interlocked.Increment(ref _senderQueueDepth);
        }
        else
        {
            Interlocked.Increment(ref _droppedBySenderQueue);
            Interlocked.Add(ref _dropped, count);
            Interlocked.Add(ref _pending, -count);
            for (int i = 0; i < count; i++)
            {
                Interlocked.Increment(ref StatOf(shard.Items[i].MsgId).Dropped);
                if (shard.Items[i].Owned) ReturnBody(shard.Items[i].Body);
            }
            Log.Warn($"[scene-downlink] 网关 {sender.Key} 发送队列已满，丢弃 {count} 条（{batchBytes}B）");
        }

        shard.Clear();
    }

    /// <summary>按 endpoint key 取发送分片；key 为空表示走默认服务名（单网关/兼容路径）。</summary>
    private EndpointSender[] GetSenders(string key, string host, int port)
    {
        return _senders.GetOrAdd(key, _ =>
        {
            var arr = new EndpointSender[SenderShards];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = new EndpointSender(string.IsNullOrEmpty(key) ? "" : key + "#" + i, host, port, SendBatchAsync);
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
                long allocStart = GC.GetAllocatedBytesForCurrentThread();
                try
                {
                    _send(this, batch).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Log.Warn($"[scene-downlink] 发送器 {Key} 异常：{ex.Message}");
                }
                finally
                {
                    Interlocked.Add(ref Metrics.AllocSenderThread,
                        GC.GetAllocatedBytesForCurrentThread() - allocStart);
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
            batchBytes += PushBatchBudget.ItemBytes(ItemLen(batch.Items[i]));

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

            // 状态包 body 是池化的：发送完成（成功或失败）后归还。
            for (int i = 0; i < count; i++)
                if (batch.Items[i].Owned) ReturnBody(batch.Items[i].Body);

            long dt = Stopwatch.GetTimestamp() - t0;
            Interlocked.Increment(ref _rpcCalls);
            Interlocked.Add(ref _rpcTicks, dt);
            if (dt > Interlocked.Read(ref _rpcMaxTicks)) Interlocked.Exchange(ref _rpcMaxTicks, dt);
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
        try { _flusher?.Join(500); } catch { }

        // 2) 把一级队列剩余条目投递出去
        try
        {
            for (int guard = 0; guard < 512 && !_queue.IsEmpty; guard++)
                if (!DrainRound()) break;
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
    }
}
