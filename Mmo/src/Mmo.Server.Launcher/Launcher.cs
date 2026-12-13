using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Game.Combat;
using Mmo.Game.Items;
using Mmo.Server.Core.Auth;
using Mmo.Server.Core.Base;
using Mmo.Server.Core.Http;
using Mmo.Server.Data;
using Mmo.Server.Gateway;
using Mmo.Server.Gateway.Rpc;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Launcher;

/// <summary>
/// Launcher：**只装配网关进程**。
/// <para>
/// 网关负责：客户端连接、鉴权、把业务请求路由到各服务、把场景推送写回客户端。
/// Base / Scene / Data / Center / Trade / Chat / 登录服都是独立进程。
/// </para>
/// </summary>
public sealed class Launcher
{
    private const string Secret = "mmo-dev-secret-change-me";

    private MmoConfig _cfg;
    private TokenService _tokens;
    private AuthService _authService;
    private GatewayService _gateway;
    private GatewayPushServer _pushServer;
    private Mmo.Shared.Redis.RedisServiceRegistry _gwRegistry;

    private SceneRouter _sceneRouter;

    private CancellationTokenSource _cts;
    private System.Runtime.InteropServices.PosixSignalRegistration _sigtermReg;
    private int _shutdownRequested;

    public Launcher() { }

    public async Task RunAsync()
    {
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        _cfg = MmoConfig.Load(baseDir);

        // 线程池下限：只放宽"按需补线程"的策略，不预创建线程。
        // 影响的是**连接建立率**：可用线程不足时，HTTP accept 的异步续体被推迟，
        // 8080 的 listen backlog 填满后，内核直接对新连接回 RST。
        // ⚠️ 这不是提速开关；MySQL max_connections=151 是另一个更硬的上限。
        ThreadPool.GetMinThreads(out int minW, out int minIo);
        int workerFloor = int.TryParse(Environment.GetEnvironmentVariable("MMO_GATEWAY_MIN_WORKERS"), out int desired)
            && desired is >= 1 and <= 512 ? desired : 200;
        ThreadPool.SetMinThreads(Math.Max(minW, workerFloor), Math.Max(minIo, 200));
        ThreadPool.GetMinThreads(out int newW, out int newIo);

        Log.Info("================ 网关启动 ================");
        Log.Info($"[threadpool] 下限 {minW}/{minIo} → {newW}/{newIo}");
        Log.Info($"配置: gateway={_cfg.GatewayPort} http={_cfg.HttpPort} rpc={_cfg.GatewayRpcPort}");

        ItemIdGen.Configure(1);

        // ---- 服务发现 ----
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        // ---- 登录服是独立进程 ----
        // 网关不创建 IPlayerStore、不连数据库：省掉一个 50 连接的 MySQL 池，
        // 也让登录风暴打不到在线上玩家。
        _tokens = new TokenService(Secret);
        _authService = new AuthService(_tokens);

        // ---- 远程服务 ----
        // 回推地址：场景要把该玩家的推送发回**这台**网关。
        // 单机默认 127.0.0.1；多机部署时用 MMO_ADVERTISE_HOST 指定本机对外 IP。
        string advertiseHost = Environment.GetEnvironmentVariable("MMO_ADVERTISE_HOST") ?? "127.0.0.1";
        _sceneRouter = new SceneRouter(advertiseHost, _cfg.GatewayRpcPort);

        // ---- 网关 ----
        _gateway = new GatewayService(_cfg.GatewayPort, _authService, new BaseRpcClient(), _sceneRouter);

        // ---- 场景反向推送入口 + 聊天频道事件入口 ----
        // 两者共用 7002：都是"服务端 → 这台网关"的内部 RPC，只是处理器不同。
        _pushServer = new GatewayPushServer(_cfg.GatewayRpcPort,
            _gateway.TryPushItem,
            evt => _gateway.OnChatBroadcast(evt), _gateway.ResyncIfCurrent);
        _pushServer.Start();

        // 网关注册表：报自己的**游戏端口**和连接数，/enter 会选最闲的一台
        // 启动自检：Redis 必须可用，否则拒绝启动
        Mmo.Shared.Redis.RedisBus.RequireAvailable("gateway");
        _gwRegistry = new Mmo.Shared.Redis.RedisServiceRegistry("gateway", advertiseHost, _cfg.GatewayPort);
        _gwRegistry.Start();

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => StatsLoopAsync(_cts.Token));
        _ = Task.Run(() => FeedbackLoopAsync(_cts.Token));
        _ = Task.Run(() => MoveFlushLoopAsync(_cts.Token));

        RegisterShutdownHandlers();

        Log.Info($"网关 :{_cfg.GatewayPort}  RPC :{_cfg.GatewayRpcPort}（登录服已独立，网关不连数据库）");
        Log.Info("================ 启动完成 ================");

        try
        {
            await _gateway.StartAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }

        Shutdown();
    }

    private void RegisterShutdownHandlers()
    {
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; RequestShutdown("Ctrl+C"); };

        try
        {
            _sigtermReg = System.Runtime.InteropServices.PosixSignalRegistration.Create(
                System.Runtime.InteropServices.PosixSignal.SIGTERM,
                ctx => { ctx.Cancel = true; RequestShutdown("SIGTERM"); });
        }
        catch (PlatformNotSupportedException) { }
        catch (Exception ex) { Log.Warn($"[shutdown] SIGTERM 注册失败：{ex.Message}"); }
    }

    private void RequestShutdown(string source)
    {
        if (Interlocked.Exchange(ref _shutdownRequested, 1) != 0) return;
        Log.Info($"收到关闭信号（{source}），开始关闭…");
        try { _cts?.Cancel(); } catch { }
    }

    /// <summary>每 50ms 把各会话的最新移动目标合并成一条 RPC。</summary>
    private async Task MoveFlushLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(50, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            try { _gateway?.FlushPendingMoves(); }
            catch (Exception ex) { Log.Warn($"[move] flush failed: {ex.Message}"); }
        }
    }

    /// <summary>
    /// 每 2 秒做一次下行拥塞反馈：
    /// 窗口内丢帧 → 升一级（最高 2）；连续 3 个窗口无丢帧 → 降一级。
    /// </summary>
    private async Task FeedbackLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(2_000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            long wall = Environment.TickCount64;

            foreach (var s in _gateway.Sessions.All)
            {
                if (s.PlayerId == 0 || s.Conn == null) continue;

                // 每 30s 给场景发一次 Touch，场景据此刷新 TTL；网关崩溃时自然停止
                if (wall - s.LastSceneTouchMs >= Mmo.Shared.Common.MmoConst.SceneTouchIntervalMs)
                {
                    s.LastSceneTouchMs = wall;
                    _ = _gateway.RefreshSessionAsync(s);
                }

                long drops = s.Conn.DroppedFrames;
                long delta = drops - s.LastDroppedFrames;
                s.LastDroppedFrames = drops;

                byte level = s.CongestionLevel;

                if (delta > 0)
                {
                    // 丢得越多，升得越快
                    int step = delta > 256 ? 2 : 1;
                    level = (byte)Math.Min(2, level + step);
                    s.CleanWindows = 0;
                }
                else if (level > 0)
                {
                    s.CleanWindows++;
                    if (s.CleanWindows >= 3)
                    {
                        level--;
                        s.CleanWindows = 0;
                    }
                }

                if (level == s.CongestionLevel) continue;

                s.CongestionLevel = level;
                try { if (s.SceneHost != null) _sceneRouter.For(s.SceneHost, s.ScenePort).SetCongestion(s.PlayerId, level, s.SceneKey, s.SessionEpoch); } catch { }
            }
        }
    }

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(10_000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            _gwRegistry?.ReportLoad(_gateway.Sessions.Count);

            ThreadPool.GetMinThreads(out int pw, out int pio);
            Log.Info($"[pool] threads={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount} " +
                     $"completed={ThreadPool.CompletedWorkItemCount} min={pw}/{pio} " +
                     $"gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} " +
                     $"gcPauseMs={GC.GetTotalPauseDuration().TotalMilliseconds:F0} heapMB={GC.GetTotalMemory(false) >> 20}");
            Log.Info($"[stats] sessions={_gateway.Sessions.Count} 推送[{_pushServer.Stats}] moveIn={_gateway.MoveIn} moveOut={_gateway.MoveOut} {_gateway.StopPushStats}");
            Log.Info($"[stats] 聊天[{_gateway.ChatStats}]");
            Log.Info($"[stats] {GatewayService.PushRefusalStats}");
            Log.Info($"[stats] {Metrics.Snapshot()}");
        }
    }

    private void Shutdown()
    {
        Log.Info("正在关闭…");

        try { _gwRegistry?.Dispose(); } catch { }
        try { _sigtermReg?.Dispose(); } catch { }
        try { _gateway?.Stop(); } catch { }
        try { _pushServer?.Dispose(); } catch { }

        Log.Info("关闭完成。");
    }
}
