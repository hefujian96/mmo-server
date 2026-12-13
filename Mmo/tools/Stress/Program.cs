using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Tools.Stress;

/// <summary>
/// 分布式压测客户端。
/// <para>
/// 用法：<c>Mmo.Stress [httpPort] [count] [seconds] [rampPerSec]</c>
/// </para>
/// <para>
/// 负载配比按真实玩家行为：挂机 70% / 移动 20% / 战斗 7% / 社交 3%。
/// 每 5 秒打印一次实时曲线，结束后输出 p50/p99 与吞吐。
/// </para>
/// </summary>
internal static partial class Program
{
    private static readonly MessageRegistry Registry = MessageRegistry.CreateDefault();
    private static readonly ProtobufNetCodec Codec = new(Registry);

    private static readonly ConcurrentBag<long> LoginLatencyMs = new();
    private static readonly ConcurrentBag<long> EnterLatencyMs = new();

    private static long _connOk, _connFail, _loginFail, _entered, _lost;

    // 幂等进图自测：进图成功后故意再发一次 ReqEnterScene，断言 WorldId 不变
    private static readonly bool DupEnter = Environment.GetEnvironmentVariable("MMO_STRESS_DUP_ENTER") == "1";
    private static long _dupEnterOk, _dupEnterFail;
    private static long _enterOrderViolations;
    private static long _recvFrames, _sendFrames, _errors;

    /// <summary>至少看到过一只怪的客户端数（验证"两边都能看见怪"）。</summary>
    /// <summary>已发出的业务混合请求数。</summary>
    private static long _mixSent;

    private static long _monsterClients;

    /// <summary>收到的怪物状态包总数（场景 5Hz 推送，最直接的"推送到达"证据）。</summary>
    private static long _monsterStateFrames;
    private static long _entityStateFrames;
    private static long _entityStateEntries;
    private static long _combatBatches;
    private static long _combatEvents;
    private static long _damageDealt;

    /// <summary>
    /// 聊天压测：每个 bot 每 N 秒发一条世界消息（0 = 关闭，走原来的 3% 社交分支）。
    /// <para>
    /// 为什么需要它：现状只有行为型 bot 的 3% 社交分支会发聊天，1800 人最多 ~15 条/秒，
    /// 压不到"网关 fan-out"的极限。有了这个旋钮，聊天速率可以独立调：
    /// <c>全服 R ≈ 每 bot 速率 × bot 数</c>。
    /// </para>
    /// </summary>
    private static readonly int ChatEverySec = EnvInt("MMO_STRESS_CHAT", 0);

    /// <summary>业务混合：每 N 秒打一个只读业务接口（商城/邮件/竞技场/排行/活动/副本/家园/养成）。</summary>
    private static readonly int MixEverySec = EnvInt("MMO_STRESS_MIX", 0);

    /// <summary>true = 账号名带时间戳（每轮全新账号；默认 false = 同前缀复用，便于多轮对比）。</summary>
    private static readonly bool FreshAccounts = EnvInt("MMO_STRESS_FRESH", 0) == 1;

    private static long _chatSent;
    private static long _chatAcks;
    private static long _chatPushes;

    private static int EnvInt(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? v : fallback;

    private static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        if (args.Length > 0 && args[0] == "--online") return await RunOnlineAsync(args);

        // 裸连接模式：只建 TCP，不发任何协议包。用来隔离"连不上"是网关还是登录服的问题。
        if (args.Length > 0 && args[0] == "raw")
        {
            int rport = args.Length > 1 ? int.Parse(args[1]) : 7001;
            int rn = args.Length > 2 ? int.Parse(args[2]) : 400;
            int rh = args.Length > 3 ? int.Parse(args[3]) : 20;
            return await RawConnectTest(rport, rn, rh);
        }

        int httpPort = args.Length > 0 ? int.Parse(args[0]) : 8080;
        int count = args.Length > 1 ? int.Parse(args[1]) : 200;
        int seconds = args.Length > 2 ? int.Parse(args[2]) : 30;
        int rampPerSec = args.Length > 3 ? int.Parse(args[3]) : 50;
        string prefix = args.Length > 4 ? args[4] : "s";   // 多压测进程时避免重名

        // 第 6 个参数（可选）：host:port，强制所有客户端连这一台网关，
        // 用于双网关验证——不传则照旧由 /enter 按 Redis 负载分配。
        string gwHost = null;
        int gwPort = 0;
        if (args.Length > 5 && !string.IsNullOrWhiteSpace(args[5]))
        {
            var gp = args[5].Split(':');
            if (gp.Length == 2 && int.TryParse(gp[1], out gwPort) && gwPort > 0) gwHost = gp[0];
            else Console.WriteLine($"[warn] 网关参数 '{args[5]}' 非法，改为 /enter 自动分配");
        }

        Console.WriteLine("================ Mmo 压测 ================");
        Console.WriteLine($"目标 http://127.0.0.1:{httpPort}  并发={count}  时长={seconds}s  放量={rampPerSec}/s  前缀={prefix}");
        Console.WriteLine(gwHost != null
            ? $"网关 强制 {gwHost}:{gwPort}（覆盖 /enter 结果）"
            : "网关 由 /enter 按 Redis 负载分配");
        Console.WriteLine();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 60));
        var sw = Stopwatch.StartNew();

        // 实时曲线
        var reporter = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && sw.Elapsed.TotalSeconds < seconds + 5)
            {
                await Task.Delay(5000).ConfigureAwait(false);
                if (cts.IsCancellationRequested) break;
                long online = Math.Max(0, Interlocked.Read(ref _entered) - Interlocked.Read(ref _lost));
                Console.WriteLine($"  [{sw.Elapsed.TotalSeconds,5:F0}s] 在线={online,6}  收={Interlocked.Read(ref _recvFrames),9}  " +
                                  $"发={Interlocked.Read(ref _sendFrames),7}  错误={Interlocked.Read(ref _errors),5}");
            }
        });

        // 阶梯放量
        var clients = new List<StressClient>(count);
        for (int i = 0; i < count; i++)
        {
            if (cts.IsCancellationRequested) break;

            clients.Add(new StressClient(i, httpPort, prefix, gwHost, gwPort, cts.Token));

            if ((i + 1) % rampPerSec == 0)
            {
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }

        // 等它们连上来
        await Task.Delay(3000).ConfigureAwait(false);

        // 等到时间
        var remain = seconds - sw.Elapsed.TotalSeconds;
        if (remain > 0) await Task.Delay(TimeSpan.FromSeconds(remain)).ConfigureAwait(false);

        // 收尾
        cts.Cancel();
        foreach (var c in clients) c.Dispose();
        try { await reporter.ConfigureAwait(false); } catch { }

        PrintReport(count, seconds);
        return _errors == 0 && _lost == 0 && _entered == count && _loginFail == 0 && _connFail == 0 ? 0 : 1;
    }

    /// <summary>裸连接测试：只建 TCP 连接并保持，不发协议包。</summary>
    private static async Task<int> RawConnectTest(int port, int count, int holdSec)
    {
        Console.WriteLine($"=== RAW connect test: port={port} count={count} hold={holdSec}s ===");

        var ok = 0;
        var fail = 0;
        var held = new List<TcpClient>(count);
        var gate = new SemaphoreSlim(0);

        for (int i = 0; i < count; i++)
        {
            var c = new TcpClient();
            try
            {
                await c.ConnectAsync("127.0.0.1", port).ConfigureAwait(false);
                c.NoDelay = true;
                held.Add(c);
                Interlocked.Increment(ref ok);
            }
            catch
            {
                Interlocked.Increment(ref fail);
                try { c.Dispose(); } catch { }
            }

            if ((i + 1) % 100 == 0)
                Console.WriteLine($"  tried={i + 1} ok={Volatile.Read(ref ok)} fail={Volatile.Read(ref fail)}");
        }

        Console.WriteLine($"  RESULT ok={ok} fail={fail} (total {count})");

        await Task.Delay(holdSec * 1000).ConfigureAwait(false);

        foreach (var c in held) try { c.Dispose(); } catch { }

        Console.WriteLine($"  closed {held.Count} sockets");
        return fail == 0 ? 0 : 1;
    }

    private static void PrintReport(int planned, int seconds)
    {
        var login = LoginLatencyMs.OrderBy(x => x).ToArray();
        var enter = EnterLatencyMs.OrderBy(x => x).ToArray();

        double Pct(long[] arr, double p)
        {
            if (arr.Length == 0) return 0;
            int i = (int)Math.Clamp(Math.Ceiling(arr.Length * p) - 1, 0, arr.Length - 1);
            return arr[i];
        }

        long recv = Interlocked.Read(ref _recvFrames);
        long send = Interlocked.Read(ref _sendFrames);
        long ok = Interlocked.Read(ref _connOk);

        Console.WriteLine();
        Console.WriteLine("================ 压测报告 ================");
        Console.WriteLine($"  计划连接        {planned}");
        Console.WriteLine($"  连接成功        {ok}");
        Console.WriteLine($"  连接失败        {Interlocked.Read(ref _connFail)}");
        Console.WriteLine($"  登录失败        {Interlocked.Read(ref _loginFail)}");
        if (DupEnter)
            Console.WriteLine($"  幂等进图        ok={Interlocked.Read(ref _dupEnterOk)} fail={Interlocked.Read(ref _dupEnterFail)}");
        Console.WriteLine($"  进图乱序        {Interlocked.Read(ref _enterOrderViolations)}");
        Console.WriteLine();
        Console.WriteLine($"  登录 p50        {Pct(login, 0.50):F0} ms");
        Console.WriteLine($"  登录 p99        {Pct(login, 0.99):F0} ms");
        Console.WriteLine($"  进图 p50        {Pct(enter, 0.50):F0} ms");
        Console.WriteLine($"  进图 p99        {Pct(enter, 0.99):F0} ms");
        Console.WriteLine();
        Console.WriteLine($"  收包总数        {recv}");
        Console.WriteLine($"  发包总数        {send}");
        Console.WriteLine($"  收包速率        {recv / Math.Max(1, seconds)} /s");
        Console.WriteLine($"  发包速率        {send / Math.Max(1, seconds)} /s");
        Console.WriteLine($"  看到怪的客户端  {Interlocked.Read(ref _monsterClients)} / {ok}");
        Console.WriteLine($"  怪物状态包      {Interlocked.Read(ref _monsterStateFrames)}");
        Console.WriteLine($"  聚合状态包      {Interlocked.Read(ref _entityStateFrames)}（实体 {Interlocked.Read(ref _entityStateEntries)}）");
        Console.WriteLine($"  战斗表现包      {Interlocked.Read(ref _combatBatches)}（事件 {Interlocked.Read(ref _combatEvents)}）");
        Console.WriteLine($"  自己造成伤害    {Interlocked.Read(ref _damageDealt)}");

        long chatSent = Interlocked.Read(ref _chatSent);
        long chatAcks = Interlocked.Read(ref _chatAcks);
        long chatPush = Interlocked.Read(ref _chatPushes);
        long secs = Math.Max(1, seconds);

        if (ChatEverySec > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"  聊天发送        {chatSent}（{chatSent / secs}/s，每 bot 每 {ChatEverySec}s 一条）");
            Console.WriteLine($"  聊天回执帧      {chatAcks}（{chatAcks / secs}/s）");
            Console.WriteLine($"  聊天推送帧      {chatPush}（{chatPush / secs}/s，应 ≈ 全服世界消息速率 × 本 bot 存活时长）");
        }

        Console.WriteLine($"  错误            {Interlocked.Read(ref _errors)}");
        Console.WriteLine("==========================================");

        // 机器可读摘要（纯 ASCII）：受限终端/脚本里可以直接 grep 这一行
        Console.WriteLine($"SUMMARY conn={ok} connFail={Interlocked.Read(ref _connFail)} " +
                          $"loginFail={Interlocked.Read(ref _loginFail)} err={Interlocked.Read(ref _errors)} " +
                          $"entered={Interlocked.Read(ref _entered)} lost={Interlocked.Read(ref _lost)} " +
                          $"loginP99={Pct(login, 0.99):F0} enterP99={Pct(enter, 0.99):F0} " +
                          $"recv={recv} send={send} " +
                          $"monsterClients={Interlocked.Read(ref _monsterClients)} " +
                          $"monsterState={Interlocked.Read(ref _monsterStateFrames)} " +
                          $"statePkts={Interlocked.Read(ref _entityStateFrames)} " +
                          $"stateEnts={Interlocked.Read(ref _entityStateEntries)} " +
                          $"combatBatches={Interlocked.Read(ref _combatBatches)} " +
                          $"combatEvents={Interlocked.Read(ref _combatEvents)} " +
                          $"damageDealt={Interlocked.Read(ref _damageDealt)} " +
                          $"chatSent={chatSent} chatAck={chatAcks} chatPush={chatPush} mix={Interlocked.Read(ref _mixSent)}");
    }

    // =================================================================
    //  单个压测客户端
    // =================================================================

    private sealed partial class StressClient : IDisposable
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

        private readonly int _index;
        private readonly int _httpPort;
        private readonly CancellationTokenSource _cts;
        private readonly SemaphoreSlim _sendGate = new(1, 1);

        /// <summary>强制连接指定网关（双网关验证用）；为空则用 /enter 返回的地址。</summary>
        private readonly string _gwHost;
        private readonly int _gwPort;

        private bool _sawMonster;

        private TcpClient _tcp;
        private NetworkStream _stream;
        private int _disposed;

        private long _worldId;
        private float _x, _z;

        /// <summary>出生点：非战斗 Bot 只在这附近游荡，避免全服向原点收敛导致密度持续上升。</summary>
        private float _homeX, _homeZ;
        private bool _hasHome;

        /// <summary>
        /// 游荡半径（米）：出生点 ±R。测试要"稳定密度"，不能越跑越挤。
        /// 由 MMO_STRESS_HOME_RADIUS 控制——这是密度扫描的旋钮（R 越小，视野内实体越多）。
        /// </summary>
        private static readonly float HomeRadius = ReadHomeRadius();

        /// <summary>
        /// 集结点数量（MMO_STRESS_CLUSTER）：把 Bot 分到 N 个固定集结点，制造真实"人群密度"。
        /// 0 = 各自用出生点当 home（分散铺开）。
        /// </summary>
        private static readonly int ClusterCount = ReadEnvInt("MMO_STRESS_CLUSTER", 0);

        private static readonly (float X, float Z)[] RallyPoints = BuildRallyPoints();

        private static (float X, float Z)[] BuildRallyPoints()
        {
            int n = ClusterCount;
            if (n <= 0) return Array.Empty<(float, float)>();

            var arr = new (float, float)[n];
            for (int i = 0; i < n; i++)
            {
                double a = i * Math.PI * 2.0 / n;
                arr[i] = ((float)(Math.Cos(a) * 120.0), (float)(Math.Sin(a) * 120.0));
            }
            return arr;
        }

        private static int ReadEnvInt(string name, int fallback)
        {
            var env = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(env) && int.TryParse(env, out int v) && v >= 0) return v;
            return fallback;
        }

        private static float ReadHomeRadius()
        {
            var env = Environment.GetEnvironmentVariable("MMO_STRESS_HOME_RADIUS");
            if (!string.IsNullOrEmpty(env)
                && float.TryParse(env, System.Globalization.NumberStyles.Float,
                                  System.Globalization.CultureInfo.InvariantCulture, out float r)
                && r > 0f)
                return r;

            return 40f;
        }

        // 战斗单位（怪）的实时位置：worldId → 坐标。
        // 只用于"打谁、往哪走"，所以允许过期，靠 SeenMs 淘汰。
        private sealed class MonsterSpot
        {
            public float X;
            public float Z;
            public long SeenMs;
        }

        private readonly ConcurrentDictionary<long, MonsterSpot> _monsters = new();
        private readonly Random _rng;

        /// <summary>true = 战斗型 Bot（长期贴怪输出），由 MMO_STRESS_COMBAT 控制比例。</summary>
        private readonly bool _fighter;

        /// <summary>
        /// 是否解析状态包（只有战斗型 Bot 需要它来更新怪物位置）。
        /// 非战斗型 Bot 只等登录三件套，其余消息一律不解析——否则 1800 个 Bot 光解码就吃掉半个机器。
        /// </summary>
        private readonly bool _decodeStates;

        private long _lastCastMs;
        private long _castingUntilMs;
        private long _lastPruneMs;

        private TaskCompletionSource<ResPlayerList> _listTcs;
        private TaskCompletionSource<ResSelectPlayer> _selectTcs;
        private TaskCompletionSource<ResEnterScene> _enterTcs;

        private readonly string _prefix;

        public StressClient(int index, int httpPort, string prefix, string gwHost, int gwPort, CancellationToken run)
        {
            // 由本次压测统一结束，避免长稳期间客户端在第 5 分钟全部静默退出。
            _cts = CancellationTokenSource.CreateLinkedTokenSource(run);
            _index = index;
            _httpPort = httpPort;
            _prefix = prefix;
            _gwHost = gwHost;
            _gwPort = gwPort;
            _rng = new Random(index * 7919 + 13);

            // 战斗型 Bot 比例：默认 60%（接近"真实手游地图里大部分人都在打怪"）。
            // 老的行为配比仍可用 MMO_STRESS_COMBAT=0 复现。
            int combatPct = 60;
            var env = Environment.GetEnvironmentVariable("MMO_STRESS_COMBAT");
            if (!string.IsNullOrEmpty(env) && int.TryParse(env, out int pct))
                combatPct = Math.Clamp(pct, 0, 100);

            _fighter = combatPct > 0 && (index * 37) % 100 < combatPct;

            // LIGHT=1：连战斗型 Bot 也不解析状态包（只用进视野时的位置，会略钝，但省 CPU）
            _decodeStates = _fighter && Environment.GetEnvironmentVariable("MMO_STRESS_LIGHT") != "1";

            _ = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            try
            {
                var sw = Stopwatch.StartNew();

                // 1) HTTP 登录
                // 账号名默认**按 prefix+index 固定**：多轮压测复用同一批账号，
                // 否则每轮都要新建 1000 个号，建号风暴会把 Base→Data 写批打崩、
                // loginFail 污染结论（实测第二轮 1000 人时 550 个登录失败，场景负载只有 1/3）。
                // 需要全新账号时设 MMO_STRESS_FRESH=1。
                string name = FreshAccounts
                    ? $"{_prefix}{_index}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 100000}"
                    : $"{_prefix}{_index}";
                var loginResp = await Http.PostAsync($"http://127.0.0.1:{_httpPort}/login",
                    new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json"),
                    _cts.Token).ConfigureAwait(false);

                if (!loginResp.IsSuccessStatusCode) { Interlocked.Increment(ref _loginFail); return; }

                using var doc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync().ConfigureAwait(false));
                string token = doc.RootElement.GetProperty("token").GetString();

                var loginMs = sw.ElapsedMilliseconds;
                LoginLatencyMs.Add(loginMs);

                var enterResp = await Http.PostAsync($"http://127.0.0.1:{_httpPort}/enter",
                    new StringContent(JsonSerializer.Serialize(new { token }), Encoding.UTF8, "application/json"),
                    _cts.Token).ConfigureAwait(false);

                using var edoc = JsonDocument.Parse(await enterResp.Content.ReadAsStringAsync().ConfigureAwait(false));
                string host = edoc.RootElement.GetProperty("host").GetString();
                int port = edoc.RootElement.GetProperty("port").GetInt32();

                // 双网关验证：忽略 /enter 的分配结果，连到指定那一台
                if (_gwHost != null) { host = _gwHost; port = _gwPort; }

                // 2) TCP
                _tcp = new TcpClient();
                await _tcp.ConnectAsync(host, port, _cts.Token).ConfigureAwait(false);
                _tcp.NoDelay = true;
                _stream = _tcp.GetStream();
                Interlocked.Increment(ref _connOk);

                _ = Task.Run(ReceiveLoopAsync);

                await SendAsync(Msg.ReqAuth, new ReqAuth { Token = token }).ConfigureAwait(false);

                // 3) 选角
                sw.Restart();
                _listTcs = new TaskCompletionSource<ResPlayerList>(TaskCreationOptions.RunContinuationsAsynchronously);
                await SendAsync(Msg.ReqPlayerList, new ReqPlayerList()).ConfigureAwait(false);

                var done = await Task.WhenAny(_listTcs.Task, Task.Delay(5000, _cts.Token)).ConfigureAwait(false);
                if (done != _listTcs.Task) { Interlocked.Increment(ref _loginFail); return; }

                var list = await _listTcs.Task.ConfigureAwait(false);
                if (list.Players == null || list.Players.Length == 0) { Interlocked.Increment(ref _loginFail); return; }

                _playerId = list.Players[0].PlayerId;
                _selectTcs = new TaskCompletionSource<ResSelectPlayer>(TaskCreationOptions.RunContinuationsAsynchronously);
                await SendAsync(Msg.ReqSelectPlayer, new ReqSelectPlayer { PlayerId = _playerId }).ConfigureAwait(false);
                var selectDone = await Task.WhenAny(_selectTcs.Task, Task.Delay(5000, _cts.Token)).ConfigureAwait(false);
                if (selectDone != _selectTcs.Task) { Interlocked.Increment(ref _loginFail); return; }
                if ((await _selectTcs.Task.ConfigureAwait(false)).Code != 0)
                {
                    Interlocked.Increment(ref _loginFail);
                    return;
                }

                // 4) 进图：真实测量 = 发出 ReqEnterScene → 收到 ResEnterScene
                _enterTcs = new TaskCompletionSource<ResEnterScene>(TaskCreationOptions.RunContinuationsAsynchronously);
                sw.Restart();
                await SendAsync(Msg.ReqEnterScene, new ReqEnterScene { MapId = 1 }).ConfigureAwait(false);

                var enterDone = await Task.WhenAny(_enterTcs.Task, Task.Delay(5000, _cts.Token)).ConfigureAwait(false);
                if (enterDone != _enterTcs.Task) { Interlocked.Increment(ref _loginFail); return; }

                var enterMsg = await _enterTcs.Task.ConfigureAwait(false);
                EnterLatencyMs.Add(sw.ElapsedMilliseconds);
                if (enterMsg.Code != 0 || enterMsg.WorldId <= 0)
                {
                    Interlocked.Increment(ref _errors);
                    Console.Error.WriteLine($"[enter] index={_index} code={enterMsg.Code}");
                    return;
                }
                _loginMs = loginMs;
                _enterMs = sw.ElapsedMilliseconds;
                _sceneId = enterMsg.SceneId;
                Interlocked.Increment(ref _entered);

                await Task.Delay(100, _cts.Token).ConfigureAwait(false);

                // 4.5) 幂等进图自测（可选）：再发一次 ReqEnterScene，WorldId 必须不变
                if (DupEnter && enterMsg.Code == 0)
                {
                    await Task.Delay(300, _cts.Token).ConfigureAwait(false);

                    long firstWorld = _worldId;
                    _enterTcs = new TaskCompletionSource<ResEnterScene>(TaskCreationOptions.RunContinuationsAsynchronously);
                    await SendAsync(Msg.ReqEnterScene, new ReqEnterScene { MapId = 1 }).ConfigureAwait(false);

                    var dupDone = await Task.WhenAny(_enterTcs.Task, Task.Delay(5000, _cts.Token)).ConfigureAwait(false);
                    if (dupDone == _enterTcs.Task)
                    {
                        var m2 = await _enterTcs.Task.ConfigureAwait(false);
                        if (m2.Code == 0 && m2.WorldId == firstWorld && firstWorld != 0)
                        {
                            Interlocked.Increment(ref _dupEnterOk);
                        }
                        else
                        {
                            Interlocked.Increment(ref _dupEnterFail);
                            Console.Error.WriteLine($"[dup-enter] worldId {firstWorld} -> {m2.WorldId} code={m2.Code}");
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref _dupEnterFail);
                        Console.Error.WriteLine("[dup-enter] 第二次进图超时");
                    }
                }

                // 5) 行为循环
                if (ChatEverySec > 0 && (!_onlineRun || _index % 50 == 0)) _ = Task.Run(ChatLoopAsync);
                if (_onlineRun) _ = Task.Run(BusinessLoopAsync);
                else if (MixEverySec > 0) _ = Task.Run(MixLoopAsync);

                if (_fighter) await FighterLoopAsync().ConfigureAwait(false);
                else await BehaviorLoopAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _connFail);
                // 打出来才知道失败在哪一步（HTTP 登录 / TCP / 握手）
                Console.Error.WriteLine($"[fail] {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// 聊天压测循环：每 <see cref="ChatEverySec"/> 秒发一条世界消息（±20% 抖动错开同拍）。
        /// <para>只发世界频道：它是唯一"每条消息要发给全服在线"的频道，是网关 fan-out 的最坏情况。</para>
        /// </summary>
        /// <summary>
        /// 业务混合：每 <see cref="MixEverySec"/> 秒发一个**只读**业务请求（轮转），
        /// 用来测 gateway → 各玩法服务 的 RPC 跳数与 Base/Data 读放大。响应不解析、只计数。
        /// </summary>
        private async Task MixLoopAsync()
        {
            int everyMs = Math.Max(200, MixEverySec * 1000);

            try { await Task.Delay(_rng.Next(0, Math.Min(3000, everyMs)), _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    uint id;
                    IMessage req;

                    switch (_mixIndex++ % 8)
                    {
                        case 0: id = Msg.ReqShopList; req = new ReqShopList(); break;
                        case 1: id = Msg.ReqMailList; req = new ReqMailList(); break;
                        case 2: id = Msg.ReqArenaInfo; req = new ReqArenaInfo(); break;
                        case 3 when !Mmo.Shared.Redis.RankWriter.Enabled:
                            // 保留该时间槽，避免把排名负载转移给其余服务。
                            await Task.Delay(everyMs, _cts.Token).ConfigureAwait(false);
                            continue;
                        case 3: id = Msg.ReqRankTop; req = new ReqRankTop { Type = 1, Count = 10 }; break;
                        case 4: id = Msg.ReqActivityList; req = new ReqActivityList(); break;
                        case 5: id = Msg.ReqDungeonList; req = new ReqDungeonList(); break;
                        case 6: id = Msg.ReqHomeInfo; req = new ReqHomeInfo(); break;
                        default: id = Msg.ReqLifeInfo; req = new ReqLifeInfo(); break;
                    }

                    await SendAsync(id, req).ConfigureAwait(false);
                    Interlocked.Increment(ref _mixSent);
                }
                catch (OperationCanceledException) { return; }
                catch { }

                try { await Task.Delay(everyMs, _cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        private int _mixIndex;
        private async Task ChatLoopAsync()
        {
            int everyMs = Math.Max(100, ChatEverySec * 1000);

            // 首条消息只抖 0~2s：如果按 everyMs 抖，bot 进图后的"第一条"会拖到测试末尾，
            // 全服速率就压在爬坡期（实测 1000 bot / 20s 时只跑到预期的一半）。
            try { await Task.Delay(_rng.Next(0, Math.Min(2000, everyMs)), _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            long seq = 0;

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await SendAsync(Msg.ReqChatSend, new ReqChatSend
                    {
                        Channel = 0,
                        Content = $"c{_index}-{++seq}",
                        ClientMsgId = seq,
                    }).ConfigureAwait(false);

                    Interlocked.Increment(ref _chatSent);

                    int jitter = _rng.Next(-everyMs / 5, everyMs / 5 + 1);
                    await Task.Delay(Math.Max(100, everyMs + jitter), _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch { Interlocked.Increment(ref _errors); }
            }
        }

        /// <summary>按真实玩家配比跑：挂机 70% / 移动 20% / 战斗 7% / 社交 3%</summary>
        private async Task BehaviorLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                int roll = _rng.Next(100);

                try
                {
                    if (roll < 70)
                    {
                        // 挂机：只心跳
                        await Task.Delay(3000 + _rng.Next(3000), _cts.Token).ConfigureAwait(false);
                        await SendAsync(Msg.ReqHeartbeat, new ReqHeartbeat
                        {
                            ClientTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        }).ConfigureAwait(false);
                    }
                    else if (roll < 90)
                    {
                        // 移动：可选高频模式，用来验证网关的输入合并
                        int moves = Environment.GetEnvironmentVariable("MMO_STRESS_FAST_MOVE") == "1" ? 10 : 1;
                        for (int i = 0; i < moves && !_cts.IsCancellationRequested; i++)
                        {
                            // 在出生点附近游荡：全服都往原点跑会让密度单调上升，时长一长就不是同一负载了
                            float tx = PickWanderX();
                            float tz = PickWanderZ();
                            await SendAsync(Msg.ReqMoveTo, new ReqMoveTo { X = tx, Z = tz }).ConfigureAwait(false);
                            if (moves > 1) await Task.Delay(20, _cts.Token).ConfigureAwait(false);
                        }
                        await Task.Delay(1000 + _rng.Next(2000), _cts.Token).ConfigureAwait(false);
                    }
                    else if (roll < 97)
                    {
                        // 战斗（顺手打一下，不追怪）
                        long target = PickNearestMonster(45f, out _, out _);
                        if (target != 0)
                        {
                            await SendAsync(Msg.ReqAttack, new ReqAttack { TargetWorldId = target }).ConfigureAwait(false);
                            await SendAsync(Msg.ReqCast, new ReqCast { SkillId = 1001, TargetWorldId = target })
                                .ConfigureAwait(false);
                        }
                        await Task.Delay(800 + _rng.Next(1200), _cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        // 社交：聊天压测模式（MMO_STRESS_CHAT>0）由独立 ChatLoop 负责，这里不再发，避免重复
                        if (ChatEverySec <= 0)
                        {
                            await SendAsync(Msg.ReqChatSend, new ReqChatSend { Channel = 0, Content = "stress hi" })
                                .ConfigureAwait(false);
                        }
                        await Task.Delay(2000, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { break; }
            }
        }

        /// <summary>
        /// 战斗型 Bot：找最近的怪 → 走过去 → 贴脸普攻 + 火球循环。
        /// <para>
        /// 这条路径才是"真实 MMO 地图的战斗量级"：1000+ 玩家持续输出，
        /// 而不是原来 7% 动作占比里再乘一堆 3 秒 sleep。
        /// </para>
        /// </summary>
        private async Task FighterLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    // 读条中不要移动：服务端把"读条中移动"判定为打断（ResCastInterrupt），
                    // 真实玩家也不会边跑边读条。等 1.6 秒（火球读条 1.5s）再动。
                    if (Environment.TickCount64 < _castingUntilMs)
                    {
                        await Task.Delay(120, _cts.Token).ConfigureAwait(false);
                        continue;
                    }

                    long target = PickNearestMonster(50f, out float tx, out float tz);

                    if (target == 0)
                    {
                        // 视野里没怪：往营地密集区走，换个地方找
                        float wx = PickWanderX();
                        float wz = PickWanderZ();
                        await SendAsync(Msg.ReqMoveTo, new ReqMoveTo { X = wx, Z = wz }).ConfigureAwait(false);
                        await Task.Delay(1000 + _rng.Next(600), _cts.Token).ConfigureAwait(false);
                        continue;
                    }

                    float dx = tx - _x;
                    float dz = tz - _z;
                    float dist = MathF.Sqrt(dx * dx + dz * dz);

                    if (dist > 2.2f)
                    {
                        // 服务端按 12 米/秒走，不需要每 50ms 发一次；近了再加快
                        await SendAsync(Msg.ReqMoveTo, new ReqMoveTo { X = tx, Z = tz }).ConfigureAwait(false);
                        await Task.Delay(dist > 12f ? 350 : 180, _cts.Token).ConfigureAwait(false);
                        continue;
                    }

                    await SendAsync(Msg.ReqAttack, new ReqAttack { TargetWorldId = target }).ConfigureAwait(false);

                    long now = Environment.TickCount64;
                    if (now - _lastCastMs >= 3200)
                    {
                        _lastCastMs = now;
                        _castingUntilMs = now + 1600;
                        await SendAsync(Msg.ReqCast, new ReqCast { SkillId = 1001, TargetWorldId = target })
                            .ConfigureAwait(false);
                    }

                    await Task.Delay(280 + _rng.Next(120), _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(500, _cts.Token).ConfigureAwait(false); }
            }
        }

        /// <summary>游荡目标：出生点 ± HomeRadius（没有出生点时退化为原点附近）。</summary>
        private float PickWanderX()
            => _hasHome
                ? _homeX + (float)(_rng.NextDouble() * HomeRadius * 2 - HomeRadius)
                : (float)(_rng.NextDouble() * HomeRadius * 2 - HomeRadius);

        private float PickWanderZ()
            => _hasHome
                ? _homeZ + (float)(_rng.NextDouble() * HomeRadius * 2 - HomeRadius)
                : (float)(_rng.NextDouble() * HomeRadius * 2 - HomeRadius);

        /// <summary>找半径内最近的活怪；同时顺手淘汰 10 秒没更新过的目标（多半已经死了）。</summary>
        private long PickNearestMonster(float radius, out float tx, out float tz)
        {
            long best = 0;
            float bestSq = radius * radius;
            tx = 0;
            tz = 0;

            long now = Environment.TickCount64;
            bool prune = now - _lastPruneMs > 5000;
            if (prune) _lastPruneMs = now;

            foreach (var kv in _monsters)
            {
                var spot = kv.Value;
                // 怪物站着不动时不会发状态包，SeenMs 会一直不变；
                // 这里只做"兜底淘汰"，真正失效靠 ResEntityLeave / ResDeath。
                if (prune && now - spot.SeenMs > 30_000)
                {
                    _monsters.TryRemove(kv.Key, out _);
                    continue;
                }

                float dx = spot.X - _x;
                float dz = spot.Z - _z;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestSq)
                {
                    bestSq = d2;
                    best = kv.Key;
                    tx = spot.X;
                    tz = spot.Z;
                }
            }

            return best;
        }

        private async Task SendAsync(uint msgId, IMessage msg)
        {
            if (_stream == null || _cts.IsCancellationRequested) return;
            try
            {
                // 聊天、战斗和混合请求共用一条 TCP 连接，同一时刻只允许一次写入。
                await _sendGate.WaitAsync(_cts.Token).ConfigureAwait(false);
                var buf = ArrayPool<byte>.Shared.Rent(FrameHeader.MaxFrameLength);
                try
                {
                    int n = Codec.Encode(msgId, 0, Channel.Reliable, msg, buf);
                    if (n <= 0) { Interlocked.Increment(ref _errors); return; }
                    await _stream.WriteAsync(buf.AsMemory(0, n), _cts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref _sendFrames);
                    if (_onlineRun)
                    {
                        if (msgId == Msg.ReqMoveTo) Interlocked.Increment(ref _moves);
                        if (msgId == Msg.ReqAttack || msgId == Msg.ReqCast) Interlocked.Increment(ref _attacks);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                    _sendGate.Release();
                }
            }
            catch (Exception) when (_cts.IsCancellationRequested) { }
            catch { Interlocked.Increment(ref _errors); }
        }

        private async Task ReceiveLoopAsync()
        {
            // 5,000 个本机机器人按需扩容，避免仅接收缓冲就常驻 312.5 MiB。
            var buf = new byte[_onlineRun ? 4096 : FrameHeader.MaxFrameLength];
            int len = 0;

            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    int n = await _stream.ReadAsync(buf.AsMemory(len), _cts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    len += n;

                    int offset = 0;
                    while (len - offset >= FrameHeader.Size)
                    {
                        var span = buf.AsSpan(offset, len - offset);
                        if (!FrameHeader.TryRead(span, out var header)) return;

                        int total = (int)header.Length;
                        if (span.Length < total)
                        {
                            // 头已校验最大帧长，扩容后由下方逻辑保留半帧。
                            if (total > buf.Length) Array.Resize(ref buf, Math.Min(FrameHeader.MaxFrameLength, Math.Max(total, buf.Length * 2)));
                            break;
                        }

                        OnFrame(in header, span.Slice(FrameHeader.Size, total - FrameHeader.Size));
                        offset += total;
                    }

                    if (offset > 0)
                    {
                        int remain = len - offset;
                        if (remain > 0) Buffer.BlockCopy(buf, offset, buf, 0, remain);
                        len = remain;
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException || _cts.IsCancellationRequested) { }
            catch (Exception) { Interlocked.Increment(ref _errors); }
            finally
            {
                if (!_cts.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _lost);
                    Dispose();
                }
            }
        }

        /// <summary>
        /// 只解析决策需要的消息。所有 Bot 都要登录三件套；战斗型额外要怪物/自己位置与战斗事件。
        /// 非战斗型 Bot 连状态包都不解析——1800 个 Bot 光解码 1.4M 实体/秒就会明显抢服务器 CPU。
        /// </summary>
        private bool ShouldDecode(uint msgId)
        {
            if (msgId == Msg.ResEnterScene || msgId == Msg.ResPlayerList || msgId == Msg.ResSelectPlayer)
                return true;

            if (_onlineRun && (msgId == _expected || msgId == Msg.ResPickup || msgId == Msg.ResChatSend)) return true;
            if (!_fighter) return false;

            if (msgId == Msg.ResEntityStates) return _decodeStates;

            return msgId == Msg.ResEntityEnter
                || msgId == Msg.ResEnterAOI
                || msgId == Msg.ResEntityLeave
                || msgId == Msg.ResSyncStatus
                || msgId == Msg.ResMoveTo
                || msgId == Msg.ResDeath
                || msgId == Msg.ResCombatBatch;
        }

        private void OnFrame(in FrameHeader header, ReadOnlySpan<byte> payload)
        {
            _pushWindow?.Observe(in header);
            Interlocked.Increment(ref _recvFrames);

            // 怪物状态包不解析内容，只计数：这是"场景推送真的到了客户端"的最直接证据
            if (header.MsgId == Msg.ResMonsterState)
                Interlocked.Increment(ref _monsterStateFrames);

            // 聊天：只按消息号计数，**不解析内容**（2000 bot × R 条/s 解析会拖垮压测机）
            if (header.MsgId == Msg.ResChatMessage) Interlocked.Increment(ref _chatPushes);
            else if (header.MsgId == Msg.ResChatSend) Interlocked.Increment(ref _chatAcks);

            if (header.MsgId == Msg.ResEntityStates)
                Interlocked.Increment(ref _entityStateFrames);

            if (!ShouldDecode(header.MsgId)) return;

            IMessage msg;
            try { msg = Codec.Decode(in header, payload); }
            catch { return; }

            if (_onlineRun)
            {
                if (header.MsgId == _expected) _response?.TrySetResult(msg);
                if (msg is ResPickup pickup) { if (pickup.Code == 0) Interlocked.Increment(ref _picked); else Interlocked.Increment(ref _pickupRejected); }
                if (msg is ResChatSend chat && chat.Code != 0) Interlocked.Increment(ref _chatRejected);
                if (msg is ResEntityEnter entity && entity.Entity?.Kind == 3) TryPickup(entity.Entity);
            }

            switch (msg)
            {
                case ResPlayerList m: _listTcs?.TrySetResult(m); break;

                case ResSelectPlayer m:
                    _selectTcs?.TrySetResult(m);
                    break;

                case ResEnterScene m:
                    _enterTcs?.TrySetResult(m);
                    _worldId = m.WorldId; _x = m.X; _z = m.Z;
                    _homeX = m.X; _homeZ = m.Z; _hasHome = true;

                    // 密度扫描：把 Bot 分到固定集结点，让"视野内人数"真正随参数变化
                    if (RallyPoints.Length > 0)
                    {
                        var rp = RallyPoints[_index % RallyPoints.Length];
                        _homeX = rp.X;
                        _homeZ = rp.Z;
                    }
                    break;

                case ResEntityStates m:
                {
                    var states = m.States;
                    if (states == null) break;

                    Interlocked.Add(ref _entityStateEntries, states.Length);

                    // 用状态包刷新已知怪物的位置（10Hz，比自己算省事且和服务端一致）
                    long nowMs = Environment.TickCount64;
                    for (int i = 0; i < states.Length; i++)
                    {
                        var st = states[i];
                        if (!_monsters.TryGetValue(st.WorldId, out var spot)) continue;
                        spot.X = st.Xcm * 0.01f;
                        spot.Z = st.Zcm * 0.01f;
                        spot.SeenMs = nowMs;
                    }
                    break;
                }

                case ResSyncStatus m:
                    if (m.WorldId == _worldId) { _x = m.X; _z = m.Z; }
                    break;

                // 自己移动的 10Hz 权威位置，战斗 Bot 靠它判断"到没到攻击距离"
                case ResMoveTo m:
                    if (m.WorldId == _worldId) { _x = m.X; _z = m.Z; }
                    break;

                case ResEntityEnter m2 when m2.Entity != null && m2.Entity.Kind == 2:
                {
                    _monsters[m2.Entity.WorldId] = new MonsterSpot
                    {
                        X = m2.Entity.X,
                        Z = m2.Entity.Z,
                        SeenMs = Environment.TickCount64,
                    };
                    MarkMonster();
                    break;
                }

                case ResEnterAOI m3:
                {
                    // 顺序断言：ResEnterScene 必须先于第一条 ResEnterAOI（否则客户端不知道自己的 WorldId）
                    if (_worldId == 0) Interlocked.Increment(ref _enterOrderViolations);

                    bool anyMonster = false;
                    long nowAoi = Environment.TickCount64;

                    foreach (var e in m3.Entities ?? Array.Empty<EntityView>())
                    {
                        if (_onlineRun && e.Kind == 3) TryPickup(e);
                        if (e.Kind != 2) continue;
                        _monsters[e.WorldId] = new MonsterSpot { X = e.X, Z = e.Z, SeenMs = nowAoi };
                        anyMonster = true;
                    }

                    if (anyMonster) MarkMonster();
                    break;
                }

                case ResEntityLeave m4:
                    _monsters.TryRemove(m4.WorldId, out _);
                    break;

                case ResDeath m5:
                    _monsters.TryRemove(m5.WorldId, out _);
                    break;

                case ResCombatBatch m6:
                {
                    Interlocked.Increment(ref _combatBatches);
                    var evts = m6.Events;
                    if (evts == null) break;

                    Interlocked.Add(ref _combatEvents, evts.Length);
                    for (int i = 0; i < evts.Length; i++)
                    {
                        if (evts[i].Kind != CombatEventKind.Damage) continue;
                        if (evts[i].AttackerWorldId == _worldId) Interlocked.Add(ref _damageDealt, evts[i].Amount);
                    }
                    break;
                }
            }
        }

        /// <summary>第一次看见怪时给全局计数 +1（只在接收循环里调用）。</summary>
        private void MarkMonster()
        {
            if (_sawMonster) return;
            _sawMonster = true;
            Interlocked.Increment(ref _monsterClients);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _cts.Cancel(); } catch { }
            try { _stream?.Dispose(); } catch { }
            try { _tcp?.Dispose(); } catch { }
        }
    }
}
