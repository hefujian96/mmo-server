using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Game.Items;
using Mmo.Server.Core.Auth;
using Mmo.Server.Core.Base;
using Mmo.Server.Core.Http;
using Mmo.Server.Gateway;
using Mmo.Server.Scene;

namespace Mmo.Server.Launcher;

/// <summary>
/// M1 单进程启动器：把 Gateway / Scene / Base / Auth 跑在同一个进程里。
/// <para>
/// 模块之间只通过接口（<c>Mmo.Shared.Contracts</c>）交互，
/// M4 拆进程时把接口实现换成 RPC 即可，业务代码不用动。
/// </para>
/// </summary>
public sealed class Launcher
{
    public const int GatewayPort = 7001;
    public const int HttpPort = 8080;
    private const int LooperCount = 2;
    private const int TargetFps = 20;
    private const string Secret = "mmo-dev-secret-change-me";

    private readonly string _dataPath;

    private SceneScheduler _scheduler;
    private WorldScene _scene;
    private SceneService _sceneService;
    private PlayerStore _store;
    private BaseService _baseService;
    private TokenService _tokens;
    private AuthService _authService;
    private GatewayService _gateway;
    private LoginHttpServer _http;

    private CancellationTokenSource _cts;

    public Launcher(string dataPath)
    {
        _dataPath = dataPath;
    }

    public async Task RunAsync()
    {
        Log.MinLevel = LogLevel.Info;
        Log.FilePath = Path.Combine(Path.GetDirectoryName(_dataPath) ?? ".", "launcher.log");

        Log.Info("================ M1 启动 ================");
        Log.Info($"数据文件: {_dataPath}");

        ItemIdGen.Configure(1);

        // ---- 存储与业务 ----
        _store = new PlayerStore(_dataPath);
        _baseService = new BaseService(_store);

        _tokens = new TokenService(Secret);
        _authService = new AuthService(_tokens);

        // ---- 场景 ----
        var downlinkRef = new DownlinkHolder();
        _scene = new WorldScene(1, mapId: 1, downlink: downlinkRef, lineIndex: 0);
        _sceneService = new SceneService(_scene);
        _scene.OnPlayerLeft = (pid, mapId, x, z) => _baseService.SavePosition(pid, mapId, x, z);

        _scheduler = new SceneScheduler(LooperCount, TargetFps);
        _scheduler.Attach(_scene);
        _scheduler.Start();

        // ---- 网关 ----
        _gateway = new GatewayService(GatewayPort, _authService, _baseService, _sceneService);
        downlinkRef.Target = _gateway;

        // ---- HTTP 登录服 ----
        _http = new LoginHttpServer(_store, _tokens, HttpPort, "127.0.0.1", GatewayPort);
        _http.Start();

        _cts = new CancellationTokenSource();

        // ---- 指标循环 ----
        _ = Task.Run(() => StatsLoopAsync(_cts.Token));

        // ---- 优雅退出 ----
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Log.Info("收到 Ctrl+C，开始关闭…");
            _cts.Cancel();
        };

        Log.Info($"网关 :{GatewayPort}  HTTP :{HttpPort}  场景: {_scene.Name} looper={_scheduler.LooperCount} fps={TargetFps}");
        Log.Info("================ 启动完成 ================");

        try
        {
            await _gateway.StartAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }

        Shutdown();
    }

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(10_000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            Log.Info($"[stats] sessions={_gateway.Sessions.Count} scenePlayers={_scene.OnlinePlayers} " +
                     $"looper[{_scheduler.Describe()}]");
            Log.Info($"[stats] {Metrics.Snapshot()}");
            Log.Info($"[stats] {Metrics.SceneSnapshot()}");
        }
    }

    private void Shutdown()
    {
        Log.Info("正在关闭…");

        try { _gateway?.Stop(); } catch { }
        try { _http?.Stop(); } catch { }
        try { _scheduler?.Dispose(); } catch { }

        // 把场景里所有玩家位置写回，再落盘
        try
        {
            _store?.Flush();
        }
        catch (Exception ex)
        {
            Log.Error("[shutdown] flush failed", ex);
        }

        Log.Info($"关闭完成。账号 {_store?.AccountCount} / 角色 {_store?.PlayerCount}");
        _store?.Dispose();
    }

    /// <summary>
    /// 场景构造时网关还没建好，用一个可后置赋值的壳。
    /// M4 拆进程后这里换成 RPC 客户端，接口不变。
    /// </summary>
    private sealed class DownlinkHolder : Mmo.Shared.Contracts.IClientDownlink
    {
        public Mmo.Shared.Contracts.IClientDownlink Target;

        public void Send(long playerId, uint msgId, Mmo.Shared.Protocol.IMessage msg)
            => Target?.Send(playerId, msgId, msg);

        public void Broadcast(System.Collections.Generic.IReadOnlyList<long> playerIds,
                              uint msgId, Mmo.Shared.Protocol.IMessage msg)
            => Target?.Broadcast(playerIds, msgId, msg);
    }
}
