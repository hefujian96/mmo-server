using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Game.Combat;
using Mmo.Server.Data;
using Mmo.Server.Global;
using Mmo.Server.Gateway.Rpc;
using Mmo.Shared.Rpc;
using Mmo.Shared.Messages;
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
    private const string Secret = "mmo-dev-secret-change-me";

    private readonly string _fallbackDataPath;

    private MmoConfig _cfg;
    private SceneScheduler _scheduler;
    private WorldScene _scene;
    private SceneService _sceneService;
    private IPlayerStore _store;
    private Mmo.Shared.Contracts.IBaseService _baseService;
    private DataService _dataService;
    private Mmo.Shared.Contracts.IAssetService _assets;
    private SnapshotService _snapshot;
    private GlobalService _global;
    private ItemConfig _itemConfig;
    private TokenService _tokens;
    private AuthService _authService;
    private GatewayService _gateway;
    private LoginHttpServer _http;

    private CancellationTokenSource _cts;
    private PosixSignalRegistration _sigtermReg;
    private int _shutdownRequested;

    public Launcher(string fallbackDataPath)
    {
        _fallbackDataPath = fallbackDataPath;
    }

    public async Task RunAsync()
    {
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        _cfg = MmoConfig.Load(baseDir);

        Log.Info("================ M1 启动 ================");
        Log.Info($"配置: gateway={_cfg.GatewayPort} http={_cfg.HttpPort} looper={_cfg.LooperCount} fps={_cfg.TargetFps}");

        ItemIdGen.Configure(1);

        // ---- M5：服务发现（静态配置，所有进程读同一份 services.json）----
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        string dataFile = string.IsNullOrWhiteSpace(_cfg.DataFile) ? _fallbackDataPath : _cfg.DataFile;
        Log.Info($"文件存储路径: {dataFile}");
        Log.Info($"MySQL: {MySqlPlayerStore.SafeDescription(_cfg.MySql)}");

        // ---- 存储与业务 ----
        _store = StoreFactory.Create(_cfg.MySql, dataFile);
        // BaseService 已迁到 Base 进程（见 Mmo.Server.Base）

        // ---- M5：Base 是独立进程，网关只拿它的远程实现 ----
        var baseClient = new BaseRpcClient();
        _baseService = baseClient;
        _assets = baseClient;

        // 物品配置仍然需要（网关要响应客户端查询时做轻校验）
        var itemCfgPath = ItemConfig.FindDefaultFile(baseDir);
        if (itemCfgPath != null)
        {
            _itemConfig = ItemConfig.LoadFromFile(itemCfgPath);
            if (_itemConfig != null) ItemConfig.Current = _itemConfig;
        }
        _itemConfig ??= ItemConfig.Empty;

        // ---- M4 全局服务（center / trade / chat 三个 RPC 端口）----
        _global = new GlobalService(_cfg.MySql, _cfg.CenterPort, _cfg.TradePort, _cfg.ChatPort);
        _global.Start();

        _tokens = new TokenService(Secret);
        _authService = new AuthService(_tokens);

        // ---- 场景 ----
        // ---- 战斗配置（M2；文件改了可热更）----
        var cfgPath = CombatConfig.FindDefaultFile(baseDir) ?? CombatConfig.FindDefaultFile(AppContext.BaseDirectory);
        if (cfgPath != null)
        {
            var cfg = CombatConfig.LoadFromFile(cfgPath);
            if (cfg != null)
            {
                CombatConfig.Current = cfg;
                Log.Info($"[config] 战斗配置 v{cfg.Version}: 技能{cfg.SkillCount} 效果{cfg.EffectCount} Buff{cfg.AuraCount} 怪物{cfg.MonsterCount}  ← {cfgPath}");
            }
        }
        else
        {
            Log.Warn("[config] 没找到 Configs/combat.json，战斗将无法使用");
        }

        var downlinkRef = new DownlinkHolder();
        _scene = new WorldScene(1, mapId: 1, downlink: downlinkRef, lineIndex: 0);
        _scene.SetConfig(CombatConfig.Current);
        _sceneService = new SceneService(_scene);
        _scene.OnPlayerLeft = (pid, mapId, x, z) =>
        {
            _global?.SetOnline(pid, false);

            // Base 是独立进程：位置和下线都用 RPC 通知
            _ = Task.Run(async () =>
            {
                try
                {
                    string trace = Mmo.Shared.Common.Trace.Next();
                    var op = RpcCodec.MakeOpId(pid, 0, trace);

                    await RpcClient.For("base").CallAsync(RpcMethod.SavePosition,
                        new RpcSavePosReq { MapId = mapId, X = x, Z = z }, 2000, true, op).ConfigureAwait(false);

                    await RpcClient.For("base").CallAsync(RpcMethod.Offline,
                        new RpcOfflineReq { PlayerId = pid }, 2000, true, op).ConfigureAwait(false);
                }
                catch (Exception ex) { Log.Warn($"[base-rpc] leave notify failed: {ex.Message}"); }
            });
        };
        // ⚠️ 这两个回调是在 looper 线程上触发的，里面绝对不能做 IO。
        // 查库/写库一律甩到线程池，否则一帧就被 DB 卡住（M3 会换成 DataService 批量写）。
        _scene.OnPlayerGainExp = (pid, exp, level, levelUp) =>
            _ = Task.Run(() => RpcClient.For("base").CallAsync(
                    RpcMethod.GainExp,
                    new Mmo.Shared.Messages.RpcGainExpReq { Exp = exp, Level = level },
                    2000, idempotent: true,
                    opId: RpcCodec.MakeOpId(pid, 0, Mmo.Shared.Common.Trace.Next())));

        _scene.OnPlayerGainItem = (pid, tid, num, instId) =>
            _ = Task.Run(() =>
            {
                string trace = Mmo.Shared.Common.Trace.Next();
                int code = _assets.AddItem(pid, tid, num, "monster_drop", trace);
                if (code != 0) Log.Warn($"[asset] add item failed player={pid} tid={tid} code={code} trace={trace}");
            });

        _scheduler = new SceneScheduler(_cfg.LooperCount, _cfg.TargetFps);
        _scheduler.Attach(_scene);
        _scheduler.Start();

        // 刷怪必须在 looper 起来之后（SpawnFromConfig 内部只改场景状态，
        // 这里通过 Post 一个"空消息"不行，所以直接把刷怪放在挂载后、
        // 由第一次 Tick 之前的启动阶段完成——见 SceneBase.Startup）
        _scene.Startup();

        // ---- 网关 ----
        _gateway = new GatewayService(_cfg.GatewayPort, _authService, _baseService, _sceneService, _assets);
        downlinkRef.Target = _gateway;

        // ---- HTTP 登录服 ----
        _http = new LoginHttpServer(_store, _tokens, _cfg.HttpPort, "127.0.0.1", _cfg.GatewayPort);
        _http.Start();

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => StatsLoopAsync(_cts.Token));

        RegisterShutdownHandlers();

        Log.Info($"网关 :{_cfg.GatewayPort}  HTTP :{_cfg.HttpPort}  场景: {_scene.Name} looper={_scheduler.LooperCount} fps={_cfg.TargetFps}  存储={_store.Kind}");
        Log.Info("================ 启动完成 ================");

        try
        {
            await _gateway.StartAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }

        Shutdown();
    }

    /// <summary>
    /// 注册关闭信号。
    /// <para>
    /// Windows：Ctrl+C → CancelKeyPress。
    /// Linux：kill / systemd stop / docker stop 发的是 **SIGTERM**，
    ///        必须显式注册，否则进程被直接杀掉，内存数据来不及 flush。
    /// </para>
    /// </summary>
    private void RegisterShutdownHandlers()
    {
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            RequestShutdown("Ctrl+C / SIGINT");
        };

        try
        {
            _sigtermReg = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;              // 阻止默认的立即退出
                RequestShutdown("SIGTERM");
            });
            Log.Info("[shutdown] 已注册 SIGTERM（Linux kill / systemd / docker stop）");
        }
        catch (PlatformNotSupportedException)
        {
            Log.Debug("[shutdown] 本平台不支持 SIGTERM 注册");
        }
        catch (Exception ex)
        {
            Log.Warn($"[shutdown] SIGTERM 注册失败：{ex.Message}");
        }
    }

    /// <summary>幂等：多个信号源同时到达只关一次。</summary>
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

            Log.Info($"[stats] sessions={_gateway.Sessions.Count} scenePlayers={_scene.OnlinePlayers} " +
                     $"looper[{_scheduler.Describe()}]");
            Log.Info($"[stats] {Metrics.Snapshot()}");
            Log.Info($"[stats] {Metrics.SceneSnapshot()}");

        }
    }

    private void Shutdown()
    {
        Log.Info("正在关闭…");

        try { _sigtermReg?.Dispose(); } catch { }
        try { _gateway?.Stop(); } catch { }
        try { _http?.Stop(); } catch { }
        try { _scheduler?.Dispose(); } catch { }
        try { _global?.Dispose(); } catch { }
        try { _store?.Flush(); } catch (Exception ex) { Log.Error("[shutdown] flush failed", ex); }

        Log.Info("关闭完成。");
        try { _store?.Dispose(); } catch { }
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
