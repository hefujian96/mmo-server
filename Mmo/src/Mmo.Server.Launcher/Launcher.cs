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
        //  线程池下限 —— 这一行**不是**"开 200 个线程让它跑得快"。
        //
        //  它解决的是"线程饥饿"，代价是常驻线程变多（每线程预留 ~1MB 栈）。
        //
        //  实测证据（1200 并发 / 4 个压测进程，同一台机器）：
        //    · 不加这段：登录失败 893 / 1200，进图 p99 ≈ 3700ms
        //    · 加上这段：登录失败   0 / 1200，进图 p99 ≈ 1000ms
        //
        //  为什么删不掉：虽然登录主链路（GetOrCreateAccountAsync /
        //  GetPlayerListAsync / GetSpatialAsync）已经是 async，但仍有部分
        //  路径会在高并发瞬间占住池线程，而线程池默认从 CPU 核数（这里 12）
        //  起步、每秒只补充 1~2 条，来不及应付突发 → 任务在队列里排到客户端
        //  5 秒超时。
        //
        //  具体是哪些路径占住线程，尚未逐条定位。已知仍是同步的：
        //    · Base 宿主还有 10 个同步 RPC 处理器（Backpack/Equip/AddItem...）
        //    · PlayerDataRepository.Load() 完全同步（被 AssetService 首次加载调用）
        //
        //  ⚠️ 这是"止血"，不是"根治"。根治 = 把上面两处也异步化，然后删掉这段。
        //     在删之前，请先跑一遍 1200 并发压测确认登录失败仍为 0。
        // ═══════════════════════════════════════════════════════════════
        ThreadPool.GetMinThreads(out int minW, out int minIo);
        ThreadPool.SetMinThreads(Math.Max(minW, 200), Math.Max(minIo, 200));
        ThreadPool.GetMinThreads(out int newW, out int newIo);

        Log.Info("================ 网关启动 ================");
        Log.Info($"[threadpool] 下限 worker {minW}→{newW}, io {minIo}→{newIo}（防饥饿，非提速）");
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
