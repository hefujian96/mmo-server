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
/// Launcher（M5 阶段）：**只装配网关进程**。
/// <para>
/// 现在还有：Gateway、Login（HTTP）、Center/Trade/Chat。
/// 已经拆走：Base（独立进程）、Scene（独立进程）、Data（在 Base 里）。
/// 下一步：Center/Trade/Chat 也要搬出去，然后网关就只剩"管道"。
/// </para>
/// </summary>
public sealed class Launcher
{
    private const string Secret = "mmo-dev-secret-change-me";

    private readonly string _fallbackDataPath;

    private MmoConfig _cfg;
    private IPlayerStore _store;
    private TokenService _tokens;
    private AuthService _authService;
    private GatewayService _gateway;
    private GatewayPushServer _pushServer;
    private Mmo.Shared.Redis.RedisServiceRegistry _gwRegistry;
    private LoginHttpServer _http;

    private ISceneService _sceneService;
    private IAssetService _assets;

    private CancellationTokenSource _cts;
    private System.Runtime.InteropServices.PosixSignalRegistration _sigtermReg;
    private int _shutdownRequested;

    public Launcher(string fallbackDataPath) => _fallbackDataPath = fallbackDataPath;

    public async Task RunAsync()
    {
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        _cfg = MmoConfig.Load(baseDir);

        // ═══════════════════════════════════════════════════════════════
        //  线程池下限 —— **不预创建线程**，只是把"按需补线程"的上限策略放宽。
        //  线程池仍然按需创建：只有 5 个任务并发，就只有约 5 条线程。
        //
        //  实测（1200 并发 / 4 个压测进程 / 同机）：
        //    · 不设下限 (min=12/1)： 线程峰值 14~30，连接成功 1083/1200
        //    · 设下限   (min=200) ： 线程峰值 112~220，连接成功 1200/1200
        //
        //  影响的是**连接建立率**，不是登录处理速度：
        //  没有足够可用线程时，HTTP accept 的异步续体被推迟，
        //  8080 的 listen backlog 填满后，内核直接对新连接回 RST。
        //
        //  ⚠️ 注意：不要把这个数字当成"必须"。本项目还存在另一个更硬的上限：
        //     MySQL max_connections = 151，而各进程连接池上限之和约 140。
        //     压测中出现过的成批登录失败，更可能是连接数打满，而非线程饥饿。
        //     排查登录失败时两个都要看。
        // ═══════════════════════════════════════════════════════════════
        ThreadPool.GetMinThreads(out int minW, out int minIo);
        bool useFloor = Environment.GetEnvironmentVariable("MMO_TP_FLOOR") != "0";
        if (useFloor) ThreadPool.SetMinThreads(Math.Max(minW, 200), Math.Max(minIo, 200));
        ThreadPool.GetMinThreads(out int newW, out int newIo);

        Log.Info("================ 网关启动 ================");
        Log.Info($"[threadpool] 下限 {minW}/{minIo} → {newW}/{newIo}（开关 MMO_TP_FLOOR={(useFloor ? "1" : "0")}，影响连接建立率而非处理速度）");
        Log.Info($"配置: gateway={_cfg.GatewayPort} http={_cfg.HttpPort} rpc={_cfg.GatewayRpcPort}");

        ItemIdGen.Configure(1);

        // ---- 服务发现 ----
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        // ---- 登录服需要账号表（M5 阶段还没把 Login 拆出去）----
        string dataFile = string.IsNullOrWhiteSpace(_cfg.DataFile) ? _fallbackDataPath : _cfg.DataFile;
        _store = StoreFactory.Create(_cfg.MySql, dataFile);

        _tokens = new TokenService(Secret);
        _authService = new AuthService(_tokens);

        // ---- 远程服务 ----
        _sceneService = new SceneRpcClient();
        _assets = new BaseRpcClient();

        // ---- 网关 ----
        _gateway = new GatewayService(_cfg.GatewayPort, _authService, new BaseRpcClient(), _sceneService);

        // ---- 场景反向推送入口 ----
        _pushServer = new GatewayPushServer(_cfg.GatewayRpcPort,
            (pid, msgId, body) => _gateway.PushRaw(pid, msgId, body));
        _pushServer.Start();

        // 网关注册表：报自己的**游戏端口**和连接数，/enter 会选最闲的一台
        Mmo.Shared.Redis.RedisBus.Init();
        _gwRegistry = new Mmo.Shared.Redis.RedisServiceRegistry("gateway", "127.0.0.1", _cfg.GatewayPort);
        _gwRegistry.Start();

        // ---- HTTP 登录 ----
        _http = new LoginHttpServer(_store, _tokens, _cfg.HttpPort, "127.0.0.1", _cfg.GatewayPort);
        _http.Start();

        // Center / Trade / Chat 已经是独立进程（M5-3），网关只通过 RPC 访问

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => StatsLoopAsync(_cts.Token));

        RegisterShutdownHandlers();

        Log.Info($"网关 :{_cfg.GatewayPort}  RPC :{_cfg.GatewayRpcPort}  HTTP :{_cfg.HttpPort}  存储={_store.Kind}");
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

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(10_000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            _gwRegistry?.ReportLoad(_gateway.Sessions.Count);

            // 背压反馈（M5-17）：统计窗口内该玩家有没有因为发不出去而丢包。
            // 只在等级变化时通知场景，避免每 10 秒对每个在线玩家发一次 RPC。
            foreach (var s in _gateway.Sessions.All)
            {
                if (s.PlayerId == 0 || s.Conn == null) continue;

                long now = s.Conn.DroppedFrames;
                bool congested = now > s.LastDroppedFrames;
                s.LastDroppedFrames = now;

                byte level = congested ? (byte)1 : (byte)0;
                if (level == s.CongestionLevel) continue;

                s.CongestionLevel = level;
                try { _sceneService?.SetCongestion(s.PlayerId, level); } catch { }
            }

            ThreadPool.GetMinThreads(out int pw, out int pio);
            Log.Info($"[pool] threads={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount} " +
                     $"completed={ThreadPool.CompletedWorkItemCount} min={pw}/{pio}");
            Log.Info($"[stats] sessions={_gateway.Sessions.Count} 推送[{_pushServer.Stats}]");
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
        try { _http?.Stop(); } catch { }
        try { _store?.Flush(); } catch (Exception ex) { Log.Error("[shutdown] flush failed", ex); }

        Log.Info("关闭完成。");
        try { _store?.Dispose(); } catch { }
    }
}
