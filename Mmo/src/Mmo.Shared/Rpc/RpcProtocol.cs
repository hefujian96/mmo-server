using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Mmo.Shared.Protocol;
using ProtoBuf;
using Mmo.Shared.Redis;

namespace Mmo.Shared.Rpc;

/// <summary>
/// RPC 信封。复用游戏那套 16 字节帧头，消息体就是它。
/// </summary>
[ProtoContract]
public sealed class RpcEnvelope : IMessage
{
    /// <summary>请求 id，用于响应关联。</summary>
    [ProtoMember(1)] public long RequestId { get; set; }

    /// <summary>服务名（base / center / trade / chat / data）。</summary>
    [ProtoMember(2)] public string Service { get; set; } = "";

    /// <summary>方法 id（每个服务自己编号）。</summary>
    [ProtoMember(3)] public int Method { get; set; }

    /// <summary>业务载荷（protobuf 序列化后的 request/response）。</summary>
    [ProtoMember(4)] public byte[] Payload { get; set; }

    /// <summary>幂等键：写操作必须带，接收方去重。</summary>
    [ProtoMember(5)] public string OpId { get; set; } = "";

    /// <summary>traceId，贯穿全链路。</summary>
    [ProtoMember(6)] public string TraceId { get; set; } = "";

    /// <summary>0 = 成功。</summary>
    [ProtoMember(7)] public int Code { get; set; }

    [ProtoMember(8)] public string Error { get; set; } = "";

    /// <summary>true 表示这是响应。</summary>
    [ProtoMember(9)] public bool IsResponse { get; set; }

    /// <summary>场景分片键：<c>mapId &lt;&lt; 32 | lineId</c>。一个场景进程可托管多个场景，用它路由。</summary>
    [ProtoMember(10)] public long SceneKey { get; set; }

    /// <summary>
    /// 单向请求：服务端执行完**不回包**。
    /// <para>
    /// 用于"只关心到达顺序、不关心结果"的高频指令（移动/施法/攻击/拾取/设目标/心跳/背压）。
    /// 这类请求以前也要回一个空 <c>RpcAck</c>：序列化 + 一次 syscall，1 万 CCU 时约 4 万次/秒。
    /// </para>
    /// </summary>
    [ProtoMember(11)] public bool OneWay { get; set; }

    /// <summary>
    /// 幂等标记：只有带此标记的请求才进服务端结果缓存。
    /// <para>之前是"带 OpId 就缓存"，导致每个高频请求都要拿一次全局锁、拼一次字符串。</para>
    /// </summary>
    [ProtoMember(12)] public bool Idempotent { get; set; }
    [ProtoMember(13)] public long SessionEpoch { get; set; }
    [ProtoMember(14)] public int QueueBudgetMs { get; set; }
    [ProtoMember(15)] public string CommandId { get; set; } = "";
    [ProtoMember(16)] public AssetOutcome Outcome { get; set; }
    [ProtoMember(17)] public int PositionLane { get; set; }
    // 推送回执只携带负反馈，旧网关回空 ACK 仍可兼容。
    [ProtoMember(18)] public int PushStale { get; set; }
    [ProtoMember(19)] public int PushRejected { get; set; }
    [ProtoMember(20)] public int PushCritical { get; set; }
    [ProtoMember(21)] public int PushFaults { get; set; }
    [ProtoMember(22)] public int PushQueueUs { get; set; }
    [ProtoMember(23)] public int PushHandleUs { get; set; }
    [ProtoMember(24)] public int PushReplyGateUs { get; set; }
    [ProtoMember(25)] public int PushLane { get; set; }
    [ProtoIgnore] internal long PushQueuedAt, PushStartedAt, PushReplySeen, PushReadAt;
}

public enum AssetOutcome { Unspecified, Rejected, Committed, Unknown }

public enum RpcMethod : int
{
    // ---- Center: 公会 ----
    GuildCreate = 101,
    GuildApply = 102,
    GuildApprove = 103,
    GuildLeave = 104,
    GuildInfo = 105,

    /// <summary>查某个玩家所在公会（资料页用）。</summary>
    GuildOfPlayer = 106,

    /// <summary>Chat → Center：请求重推公会的全量成员快照（分片）。</summary>
    GuildSyncAll = 107,

    /// <summary>入会申请列表。</summary>
    GuildApplyList = 108,

    /// <summary>踢人。</summary>
    GuildKick = 109,

    /// <summary>改职位 / 转让会长。</summary>
    GuildSetPosition = 110,

    /// <summary>改公会公告。</summary>
    GuildSetNotice = 111,

    // ---- Center: 好友 ----
    FriendAdd = 201,
    FriendRemove = 202,
    FriendList = 203,

    /// <summary>同意/拒绝好友申请。</summary>
    FriendApprove = 204,

    /// <summary>好友申请列表。</summary>
    FriendApplyList = 205,

    /// <summary>网关 → Center：玩家上下线通知（单向下发，好友列表的在线状态靠它）。</summary>
    FriendOnline = 206,

    /// <summary>好友备注。</summary>
    FriendRemark = 207,

    /// <summary>社交黑名单：拉黑/取消。</summary>
    FriendBlock = 208,

    /// <summary>社交黑名单列表。</summary>
    FriendBlockList = 209,

    // ---- Center: 队伍（P0） ----
    TeamCreate = 801,
    TeamInvite = 802,
    TeamLeave = 803,
    TeamKick = 804,
    TeamInfo = 805,
    TeamSetLeader = 806,

    // ---- Center: 排行 ----
    RankTop = 301,
    RankMyRank = 302,

    // ---- Trade: 拍卖 ----
    AuctionList = 401,
    AuctionSell = 402,
    AuctionBuy = 403,
    AuctionCancel = 404,

    /// <summary>竞价：出价（金币冻结，被超越退回）。</summary>
    AuctionBid = 405,

    // ---- Trade: 邮件 ----
    MailList = 501,
    MailRead = 502,
    MailClaim = 503,
    MailSend = 504,

    /// <summary>一键领取（Trade）。</summary>
    MailClaimAll = 505,

    // ---- Base----
    PlayerList = 1001,
    SelectPlayer = 1002,
    GetSpatial = 1003,
    Backpack = 1004,
    Equip = 1005,
    Unequip = 1006,
    DestroyItem = 1007,
    SavePosition = 1008,
    AddItem = 1009,
    AddCoin = 1010,
    GainExp = 1011,
    Offline = 1012,

    /// <summary>托管：从背包原子扣走一件物品，返回 tid/num（拍卖上架用）。</summary>
    EscrowItem = 1013,

    /// <summary>取玩家基础资料（离线可查；聊天刷新等级 / 资料页共用）。</summary>
    PlayerProfile = 1014,

    /// <summary>批量取玩家基础资料（好友列表/公会成员补名字用，一次 RPC）。</summary>
    PlayerProfiles = 1015,

    /// <summary>商店：商品列表。</summary>
    ShopList = 1016,

    /// <summary>商店：购买（扣金币 + 发货，失败自动退款）。</summary>
    ShopBuy = 1017,

    /// <summary>装备强化（消耗金币，提升强化等级）。</summary>
    EquipStrengthen = 1018,

    /// <summary>每日签到。</summary>
    SignIn = 1019,

    /// <summary>每日首登奖励。</summary>
    DailyLogin = 1020,

    /// <summary>玩家战力快照（Battle 用；Base 是属性唯一来源）。</summary>
    PlayerStats = 1021,

    /// <summary>原子发奖：金币 + 物品一次完成，物品失败回滚金币（邮件领取用）。</summary>
    GrantReward = 1022,
    TradeSettlement = 1023,
    AssetResult = 1024,
    PickupGrant = 1025,
    ShopPurchase = 1026,
    CommitBid = 1027,
    RedeemTicket = 1028,

    // ---- Scene----
    EnterScene = 2001,
    LeaveScene = 2002,
    MoveTo = 2003,
    CastSkill = 2004,
    MeleeAttack = 2005,
    PickupDrop = 2006,
    SetTargetId = 2007,

    /// <summary>网关 → 场景：下行拥塞反馈（背压）。</summary>
    SetCongestion = 2008,

    /// <summary>网关 → 场景：玩家存活心跳（防幽灵，TTL 兜底）。</summary>
    SceneTouch = 2009,
    SceneStopPush = 2010,

    /// <summary>Base → Data：写一批变更。</summary>
    DataWriteBatch = 3001,
    DataSettleBatch = 3002,
    DataAssetCommand = 3003,
    DataReservePickup = 3004,
    DataPositionFence = 3005,
    DataPositions = 3006,

    /// <summary>场景 → 网关：反向批量推送。</summary>
    GatewayPush = 2100,
    GatewayResync = 2101,

    // ---- Activity ----
    /// <summary>活动列表（Activity 服务）。</summary>
    ActivityList = 901,

    // ---- Home（家园）----
    /// <summary>我的家园（等级/经验/家具）。</summary>
    HomeInfo = 951,

    /// <summary>摆放/移动家具。</summary>
    HomePlace = 952,

    /// <summary>拜访（看别人家园）。</summary>
    HomeVisit = 953,

    // ---- Dungeon（副本）----
    /// <summary>副本列表（次数/奖励）。</summary>
    DungeonList = 941,

    /// <summary>进副本（校验日限/等级，回地图 id）。</summary>
    DungeonEnter = 942,

    /// <summary>副本结算（发奖，防重复）。</summary>
    DungeonSettle = 943,

    // ---- Battle（异步竞技场）----
    /// <summary>竞技场信息（积分/段位/可挑战列表）。</summary>
    ArenaInfo = 931,

    /// <summary>竞技场挑战（结算输赢/积分/奖励）。</summary>
    ArenaChallenge = 932,

    // ---- Life ----
    /// <summary>Life：我的时装/坐骑/宠物。</summary>
    LifeInfo = 921,

    /// <summary>Life：解锁（消耗券）。</summary>
    LifeUnlock = 922,

    /// <summary>Life：装备。</summary>
    LifeEquip = 923,

    // ---- Chat ----
    ChatSend = 601,
    ChatHistory = 602,

    /// <summary>网关 → Chat：登记在线/路由（选角、进图各一次；也用于批量续约）。</summary>
    ChatRoute = 603,

    /// <summary>网关 → Chat：玩家下线/被踢，清路由。</summary>
    ChatLeave = 604,

    /// <summary>Chat → 网关：一条频道事件（世界/场景），网关本地过滤后 fan-out。</summary>
    ChatBroadcast = 605,

    /// <summary>Center → Chat：公会成员全量同步的一个分片。</summary>
    ChatGuildSync = 606,

    /// <summary>网关 → Chat：拉黑/解除拉黑（客户端操作）。</summary>
    ChatBlock = 607,

    /// <summary>管理 → Chat：禁言/解除禁言。</summary>
    ChatMute = 608,

    /// <summary>管理 → Chat：发系统公告（频道 4）。</summary>
    ChatAnnounce = 609,

    /// <summary>网关 → Chat：查自己的黑名单。</summary>
    ChatBlockList = 610,

    /// <summary>任意服务 → Chat：按 pid 推一条已编码的消息（推送总线）。</summary>
    ChatPush = 611,

    // ---- Line（场景分片/线路由服务）----
    /// <summary>场景进程注册/续约：SceneKey、MapId、LineId、Host、Port、Capacity。</summary>
    LineRegister = 7001,
    /// <summary>网关为进图玩家分配线路：返回 SceneKey 与场景地址。</summary>
    LineAssign = 7002,
    /// <summary>场景进程上报负载（当前在线数），供分配时选最空线路。</summary>
    LineReport = 7003,
    /// <summary>释放分配（当前无状态，保留用于将来粘性/统计）。</summary>
    LineRelease = 7004,

    /// <summary>场景停服：立即摘除本进程托管的所有线路（不等 TTL 过期）。</summary>
    LineUnregister = 7005,
}

/// <summary>
/// 进程内服务注册表：静态 services.json 载入后的落点。
/// </summary>
public sealed class ServiceRegistry
{
    private static readonly ConcurrentDictionary<string, (string host, int port)> _map = new();

    public static void Register(string service, string host, int port) => _map[service] = (host, port);

    public static bool TryResolve(string service, out string host, out int port)
    {
        if (_map.TryGetValue(service, out var v)) { host = v.host; port = v.port; return true; }
        host = null; port = 0; return false;
    }

    public static IReadOnlyDictionary<string, (string host, int port)> All => _map;
}

/// <summary>
/// RPC 服务端：一个 TCP 监听 + 方法表。
/// <para>
/// 幂等：写操作带 OpId，<see cref="OpCache"/> 记住最近的结果，重复请求直接返回上次结果。
/// </para>
/// </summary>
public sealed class RpcServer : IDisposable
{
    public const int MaxFrame = 256 * 1024;

    private readonly string _service;
    private int _port;
    private readonly MessageRegistry _registry = MessageRegistry.CreateDefault();
    private readonly ProtobufNetCodec _codec;

    private readonly Dictionary<int, Func<RpcEnvelope, RpcEnvelope>> _handlers = new();

    /// <summary>
    /// 异步处理器。用于内部有 async/await 的方法——
    /// 同步处理器里 <c>.GetAwaiter().GetResult()</c> 会阻塞线程池线程，
    /// 高并发下把池吃光就会导致 accept 停滞。
    /// </summary>
    private readonly Dictionary<int, Func<RpcEnvelope, Task<RpcEnvelope>>> _asyncHandlers = new();

    /// <summary>幂等缓存的锁。</summary>
    private readonly object _opLock = new();
    private readonly ConcurrentDictionary<string, RpcEnvelope> _opCache = new();
    private readonly Queue<string> _opOrder = new();

    private Socket _listener;
    private CancellationTokenSource _cts;
    private RedisServiceRegistry _discovery;

    /// <summary>诊断：从"收到请求"到"handler 真正开始执行"的排队耗时。</summary>
    private long _queueTicks;
    private long _dispatchCount;

    // ---- 响应/单向统计（车道线程上的成本，之前完全不可见）----
    private long _responseCount;
    private long _oneWayCount;
    private long _encodeTicks;
    private long _sendTicks;
    private long _respPayloadBytes;
    private long _cacheHits;
    private long _cacheStores;

    public double AvgQueueMs
    {
        get
        {
            long n = Interlocked.Read(ref _dispatchCount);
            return n <= 0 ? 0 : Interlocked.Read(ref _queueTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / n;
        }
    }

    /// <summary>
    /// 服务端侧统计：请求量 / 单向量 / 响应量 / 响应编码与发送耗时 / 响应线程分配 / 幂等缓存命中。
    /// <para>只给日志线程读。</para>
    /// </summary>
    public string Stats
    {
        get
        {
            long resp = Interlocked.Read(ref _responseCount);
            double Avg(long ticks)
            {
                long f = System.Diagnostics.Stopwatch.Frequency;
                return resp <= 0 || f <= 0 ? 0 : Interlocked.Read(ref ticks) * 1_000_000.0 / f / resp;
            }

            return $"req={Interlocked.Read(ref _dispatchCount)} oneWay={Interlocked.Read(ref _oneWayCount)} " +
                   $"resp={resp} encAvgUs={Avg(_encodeTicks):F1} sendAvgUs={Avg(_sendTicks):F1} " +
                   $"respKB={Interlocked.Read(ref _respPayloadBytes) >> 10} " +
                   $"cacheHit={Interlocked.Read(ref _cacheHits)} cache={Interlocked.Read(ref _cacheStores)} " +
                   $"qAvgMs={AvgQueueMs:F1} {_lanes.Stats}";
        }
    }

    public string Name => _service;
    public int Port => _port;
    public int MethodCount => _handlers.Count + _asyncHandlers.Count;
    public bool SplitPlayerLists { get; init; }

    private readonly PlayerSessions _sessions;

    public RpcServer(string service, int port, PlayerSessions sessions = null)
    {
        _sessions = sessions;
        _service = service;
        _port = port;
        _codec = new ProtobufNetCodec(_registry);
        _registry.Add(Msg.RpcEnvelopeId, typeof(RpcEnvelope));
    }

    public void Register(RpcMethod method, Func<RpcEnvelope, RpcEnvelope> handler)
        => _handlers[(int)method] = handler;

    /// <summary>注册异步处理器（推荐用于任何会碰 IO 的方法）。</summary>
    public void Register(RpcMethod method, Func<RpcEnvelope, Task<RpcEnvelope>> handler)
        => _asyncHandlers[(int)method] = handler;

    public void Start() => Start(IPAddress.Any);

    public void Start(IPAddress bindAddress)
    {
        _cts = new CancellationTokenSource();

        _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Bind(new IPEndPoint(bindAddress, _port));
        _port = ((IPEndPoint)_listener.LocalEndPoint).Port;
        _listener.Listen(128);

        ServiceRegistry.Register(_service, "127.0.0.1", _port);

        // 启动自检：Redis 必须可用，否则拒绝启动（服务发现依赖它）
        RedisBus.RequireAvailable(_service);
        string advertised = Environment.GetEnvironmentVariable("MMO_ADVERTISE_HOST");
        _discovery = new RedisServiceRegistry(_service,
            string.IsNullOrWhiteSpace(advertised) ? "127.0.0.1" : advertised, _port);
        _discovery.Start();

        _ = Task.Run(() => AcceptLoop(_cts.Token));
        RpcLog.Info($"[rpc] {_service} 监听 :{_port}，方法 {_handlers.Count + _asyncHandlers.Count} 个");
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await _listener.AcceptAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { RpcLog.Error("[rpc] accept failed", ex); continue; }

            _ = Task.Run(() => ServeAsync(socket, ct));
        }
    }

    private async Task ServeAsync(Socket socket, CancellationToken ct)
    {
        using (socket)
        {
            _sendGates[socket] = new SemaphoreSlim(1, 1);
            var buf = new byte[64 * 1024];
            int len = 0;

            try
            {
                // 只影响推送服务端的短 ACK，保留连接级回退开关。
                if (_service == "gatewayrpc" && Environment.GetEnvironmentVariable("MMO_PUSH_NODELAY") == "1")
                    socket.NoDelay = true;
                while (!ct.IsCancellationRequested)
                {
                    int n = await socket.ReceiveAsync(buf.AsMemory(len), SocketFlags.None, ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    len += n;

                    int offset = 0;
                    while (len - offset >= FrameHeader.Size)
                    {
                        var span = buf.AsSpan(offset, len - offset);
                        if (!FrameHeader.TryRead(span, out var header)) return;

                        int total = (int)header.Length;
                        if (span.Length < total) break;

                        var req = _codec.Decode(in header, span.Slice(FrameHeader.Size, total - FrameHeader.Size)) as RpcEnvelope;
                        offset += total;

                        if (req == null) continue;

                        // **读与处理解耦**：读到就派发，响应按 RequestId 回给客户端（顺序无关）。
                        // 处理完再读下一个请求会让同一条连接上的请求完全串行。
                        if (!Dispatch(socket, req, ct) && !req.OneWay)
                            await ReplyAsync(socket, req, new RpcEnvelope { Code = 503, Outcome = AssetOutcome.Rejected, Error = "RPC queue full" }, ct)
                                .ConfigureAwait(false);
                    }

                    if (offset > 0)
                    {
                        int remain = len - offset;
                        if (remain > 0) Buffer.BlockCopy(buf, offset, buf, 0, remain);
                        len = remain;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { RpcLog.Debug($"[rpc] serve error: {ex.Message}"); }
            finally { _sendGates.TryRemove(socket, out _); }
        }
    }

    /// <summary>每条连接一把发送锁：多个 handler 并发完成时要串行写 socket。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Socket, SemaphoreSlim> _sendGates = new();

    /// <summary>按 playerId 串行派发的有序车道（见 <see cref="Dispatch"/>）。</summary>
    private readonly Concurrency.OrderedLanes _lanes = new(64);
    private readonly bool _splitPush = Environment.GetEnvironmentVariable("MMO_GATEWAY_PUSH_LANES") == "4";

    /// <summary>有序车道诊断（车道数/投递/执行/失败/拒绝/最大队列）。</summary>
    public string LaneStats => _lanes.Stats;

    /// <summary>缓存回收也走对应玩家的车道，避免在写事务等待确认时卸载该玩家。</summary>
    public bool TryMaintenance(long pid, Action action)
        => _lanes.Post(pid, () => { action(); return Task.CompletedTask; });

    /// <summary>
    /// 按 key（playerId）有序派发。**同一个玩家的请求严格串行、按到达顺序执行**。
    /// <para>
    /// 之前是每个请求一个 <c>Task.Run</c>：字节顺序对了，但 handler 里的
    /// <c>_scene.Post(...)</c> 顺序由线程池调度决定，于是"移动 → 施法"可能被反过来处理。
    /// </para>
    /// <para>
    /// key 从 <c>OpId</c> 里的 pid 解析；没有 OpId 的请求（如场景下行推送批次）走共享车道，
    /// 保证批次之间也有序。
    /// </para>
    /// </summary>
    private bool Dispatch(Socket socket, RpcEnvelope req, CancellationToken ct)
    {
        long queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        long key = RpcCodec.PidOf(req.OpId);
        // 选角前没有 pid。首个请求可能创建角色，必须将同账号的查找与兜底创建串行化。
        // 只占用四个现有车道，沿用总容量、队列超时和回包规则。缺少账号时保留共享车道。
        if (SplitPlayerLists && key == 0 && (RpcMethod)req.Method == RpcMethod.PlayerList)
        {
            long account = RpcCodec.AccOf(req.OpId);
            if (account > 0) key = long.MinValue + 32 + account % 4;
        }
        // 与其他 RPC 的分区键分离。未标记的聊天、旧版场景等继续经过共享车道。
        if (_splitPush && (RpcMethod)req.Method == RpcMethod.GatewayPush && req.PushLane is >= 1 and <= 4)
            key = long.MinValue + 16 + req.PushLane;
        // 查收据是独立只读操作，不能排在正在等待 Data 回包的同玩家写事务之后。
        if ((RpcMethod)req.Method == RpcMethod.AssetResult && key > 0) key = -1 - key % 64;
        if ((RpcMethod)req.Method == RpcMethod.DataPositions && req.PositionLane is >= 1 and <= 4)
            key = long.MinValue + req.PositionLane;

        bool control = (RpcMethod)req.Method is RpcMethod.Offline or RpcMethod.LeaveScene
            or RpcMethod.SavePosition or RpcMethod.AssetResult or RpcMethod.LineRelease or RpcMethod.GatewayResync or RpcMethod.SceneStopPush;
        bool accepted = _lanes.Post(key, () => ExecuteAsync(socket, req, ct, queuedAt), req.Payload?.Length ?? 0, control);
        if (!accepted) PerfStats.For("server", _service, (RpcMethod)req.Method)?.Finish(503);
        return accepted;
    }

    private async Task ExecuteAsync(Socket socket, RpcEnvelope req, CancellationToken ct, long queuedAt)
    {
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if ((RpcMethod)req.Method == RpcMethod.GatewayPush)
        {
            req.PushQueuedAt = queuedAt;
            req.PushStartedAt = startedAt;
        }
        Interlocked.Increment(ref _dispatchCount);
        Interlocked.Add(ref _queueTicks, startedAt - queuedAt);
        var perf = PerfStats.For("server", _service, (RpcMethod)req.Method);
        perf?.Observe(PerfStats.Stage.Queue, queuedAt, startedAt);

        // 下线和释放预占即使迟到也应按会话版本处理。
        if (req.QueueBudgetMs > 0 && (RpcMethod)req.Method is not (RpcMethod.Offline or RpcMethod.LeaveScene or RpcMethod.LineRelease)
            && System.Diagnostics.Stopwatch.GetElapsedTime(queuedAt, startedAt).TotalMilliseconds >= req.QueueBudgetMs)
        {
            perf?.Finish(504);
            if (!req.OneWay) await ReplyAsync(socket, req, new RpcEnvelope { Code = 504, Outcome = AssetOutcome.Rejected, Error = "Expired in queue" }, ct)
                .ConfigureAwait(false);
            return;
        }

        // 单向请求只统计排队和执行，不生成回包样本。
        if (req.OneWay) Interlocked.Increment(ref _oneWayCount);
        if (req.QueueBudgetMs > 0)
            req.QueueBudgetMs = Math.Max(1, req.QueueBudgetMs -
                (int)System.Diagnostics.Stopwatch.GetElapsedTime(queuedAt).TotalMilliseconds);
        RpcEnvelope resp;
        try
        {
            using (perf?.Measure(PerfStats.Stage.Handle))
                resp = await HandleAsync(req).ConfigureAwait(false);
            perf?.Finish(resp?.Code ?? 0);
        }
        catch (Exception ex)
        {
            perf?.Finish(500);
            if (!req.OneWay) throw;
            RpcLog.Error($"[rpc] 单向处理失败 {req.Method}", ex);
            return;
        }
        if (!req.OneWay)
            using (perf?.Measure(PerfStats.Stage.Reply))
                await ReplyAsync(socket, req, resp, ct).ConfigureAwait(false);
    }

    private async Task ReplyAsync(Socket socket, RpcEnvelope req, RpcEnvelope resp, CancellationToken ct)
    {
        if (req.CommandId.Length > 0 && AssetMethods.IsMutation((RpcMethod)req.Method))
        {
            resp.CommandId = req.CommandId;
            if (resp.Outcome == AssetOutcome.Unspecified)
                resp.Outcome = resp.Code == 0 ? AssetOutcome.Committed :
                    resp.Code >= 500 ? AssetOutcome.Unknown : AssetOutcome.Rejected;
        }
        resp.RequestId = req.RequestId;
        resp.IsResponse = true;
        resp.Service = req.Service;
        resp.TraceId = req.TraceId;
        if (!_sendGates.TryGetValue(socket, out var gate)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RpcClient.SendTimeoutMs);
        try
        {
            var replyPerf = req.PushStartedAt == 0 ? null : PerfStats.For("server", _service, RpcMethod.GatewayPush);
            long beforeGate = req.PushStartedAt == 0 ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            await gate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                if (beforeGate != 0)
                {
                    static int Us(long a, long b) => (int)Math.Min(int.MaxValue, System.Diagnostics.Stopwatch.GetElapsedTime(a, b).TotalMicroseconds);
                    resp.PushQueueUs = Us(req.PushQueuedAt, req.PushStartedAt);
                    resp.PushHandleUs = Us(req.PushStartedAt, beforeGate);
                    long acquired = System.Diagnostics.Stopwatch.GetTimestamp();
                    resp.PushReplyGateUs = Us(beforeGate, acquired);
                    replyPerf?.Observe(PerfStats.Stage.ReplyGate, beforeGate, acquired);
                }
                await SendAsync(socket, resp, deadline.Token, replyPerf).ConfigureAwait(false);
            }
            finally { gate.Release(); }
            Interlocked.Increment(ref _responseCount);
            Interlocked.Add(ref _respPayloadBytes, resp.Payload?.Length ?? 0);
        }
        catch (Exception ex)
        {
            socket.Dispose();
            RpcLog.Debug($"[rpc] 回包中断 {req.Method}: {ex.Message}");
        }
    }

    private async Task<RpcEnvelope> HandleAsync(RpcEnvelope req)
    {
        // 网关转发携带账号与角色。选角创建纪元，进图由场景单独校验线路。
        // 已受理的跨服结算没有客户端账号，不因玩家离线或顶号而中断。
        if (RpcCodec.AccOf(req.OpId) > 0 && RpcCodec.PidOf(req.OpId) > 0 &&
            (RpcMethod)req.Method is not (RpcMethod.SelectPlayer or RpcMethod.EnterScene))
        {
            try
            {
                if (req.SessionEpoch <= 0 || !await (_sessions ?? PlayerSessions.Live)
                    .IsCurrentAsync(RpcCodec.PidOf(req.OpId), req.SessionEpoch).ConfigureAwait(false))
                    return new RpcEnvelope { Code = Common.ErrorCode.AlreadyOnline, Error = "Stale session" };
            }
            catch (Exception ex)
            {
                RpcLog.Error("[rpc] 会话校验不可用", ex);
                return new RpcEnvelope { Code = 503, Error = "Session validation unavailable" };
            }
        }

        // 幂等缓存只对**声明了 Idempotent** 的请求启用（以前是"带 OpId 就缓存"）：
        // 高频单向/非幂等请求（移动、施法、推送）不再拼字符串、不再抢 _opLock。
        // key 必须包含 Method——同一个 OpId 用在不同方法上不能互相命中
        //（曾经只按 OpId 缓存，导致 SavePosition 的结果把 Offline 吞掉）。
        bool cacheable = req.Idempotent && !req.OneWay && !string.IsNullOrEmpty(req.OpId)
            && (RpcMethod)req.Method is not (RpcMethod.AssetResult or RpcMethod.DataAssetCommand or RpcMethod.SavePosition)
            && !AssetMethods.IsMutation((RpcMethod)req.Method);
        string opKey = cacheable ? req.Method + "|" + req.OpId : null;

        if (opKey != null)
        {
            RpcEnvelope cached = null;
            lock (_opLock) { _opCache.TryGetValue(opKey, out cached); }

            if (cached != null)
            {
                Interlocked.Increment(ref _cacheHits);
                RpcLog.Debug($"[rpc] 幂等命中 {req.Service}/{req.Method} op={req.OpId}");
                return new RpcEnvelope { Code = cached.Code, Payload = cached.Payload, IsResponse = true };
            }
        }

        RpcEnvelope resp;

        if (_asyncHandlers.TryGetValue(req.Method, out var asyncHandler))
        {
            try { resp = await asyncHandler(req).ConfigureAwait(false) ?? new RpcEnvelope(); }
            catch (Exception ex)
            {
                RpcLog.Error($"[rpc] {req.Service}/{req.Method} 处理失败（async）", ex);
                return new RpcEnvelope { Code = 500, Error = ex.Message };
            }
        }
        else if (_handlers.TryGetValue(req.Method, out var handler))
        {
            try { resp = handler(req) ?? new RpcEnvelope(); }
            catch (Exception ex)
            {
                RpcLog.Error($"[rpc] {req.Service}/{req.Method} 处理失败", ex);
                return new RpcEnvelope { Code = 500, Error = ex.Message };
            }
        }
        else
        {
            return new RpcEnvelope { Code = 404, Error = $"method {req.Method} not found" };
        }

        if (opKey != null && resp.Code == 0)
        {
            Interlocked.Increment(ref _cacheStores);
            lock (_opLock)
            {
            _opCache[opKey] = new RpcEnvelope { Code = resp.Code, Payload = resp.Payload };
            _opOrder.Enqueue(opKey);

            // 只保留最近 1 万个幂等键
            while (_opOrder.Count > 10000)
            {
                var old = _opOrder.Dequeue();
                _opCache.TryRemove(old, out _);
            }
            }
        }

        return resp;
    }

    private async Task SendAsync(Socket socket, RpcEnvelope msg, CancellationToken ct, PerfStats.Series replyPerf)
    {
        // ⚠️ 这里曾经是 `new byte[MaxFrame]`（256KB）：**每个 RPC 响应**都分配一个 256KB 大对象，
        // 直接进 LOH（大对象堆）。场景每秒处理几千个 MoveTo/Attack，就是几百 MB/s 的 LOH 分配，
        // 进而把 GC 逼成"每次都是全量回收"（实测 gcN 60/60/60、GC 占墙钟 14~18%）。
        // 改为池化 + 直接从池化缓冲发送（顺带省掉一次整包拷贝）。
        var scratch = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxFrame);
        try
        {
            long tEncode = System.Diagnostics.Stopwatch.GetTimestamp();
            int n = _codec.Encode(Msg.RpcEnvelopeId, 0, Channel.Reliable, msg, scratch);
            Interlocked.Add(ref _encodeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - tEncode);
            if (n <= 0) return;

            long tSend = System.Diagnostics.Stopwatch.GetTimestamp();
            replyPerf?.Observe(PerfStats.Stage.ReplyEncode, tEncode, tSend);
            int offset = 0;
            while (offset < n)
            {
                int sent = await socket.SendAsync(scratch.AsMemory(offset, n - offset), SocketFlags.None, ct)
                    .ConfigureAwait(false);
                if (sent <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                offset += sent;
            }
            long written = System.Diagnostics.Stopwatch.GetTimestamp();
            Interlocked.Add(ref _sendTicks, written - tSend);
            replyPerf?.Observe(PerfStats.Stage.ReplyWrite, tSend, written);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public void Dispose()
    {
        try { _discovery?.Dispose(); } catch { }
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Close(); } catch { }
    }
}
