using System;
using System.Text;
using System.Threading;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Game.Combat;
using Mmo.Game.Items;
using Mmo.Server.Scene;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.SceneHost;

/// <summary>
/// Scene 进程。
/// <para>
/// 职责：**空间态与战斗**——AOI、移动、怪物 AI、技能结算、掉落、拾取。
/// 不碰：网络连接、账号、背包持久化、拍卖邮件。
/// </para>
/// <para>
/// 两个方向：
/// ① 网关 → 场景：进图/离开/移动/施法/攻击/拾取（RPC 请求）
/// ② 场景 → 网关：所有要发给客户端的数据包（<see cref="SceneDownlink"/> 批量推送）
/// </para>
/// </summary>
internal static class Program
{
    private static WorldScene _scene;
    private static SceneService _sceneService;
    private static SceneScheduler _scheduler;
    private static SceneDownlink _downlink;
    private static RpcServer _rpc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7202;

        Log.Info("================ Scene 启动 ================");

        ItemIdGen.Configure(2);

        // 战斗配置
        var cfgPath = CombatConfig.FindDefaultFile(baseDir);
        if (cfgPath != null)
        {
            var cfg = CombatConfig.LoadFromFile(cfgPath);
            if (cfg != null)
            {
                CombatConfig.Current = cfg;
                Log.Info($"[config] 战斗配置 v{cfg.Version}: 技能{cfg.SkillCount} 怪物{cfg.MonsterCount}");
            }
        }

        _downlink = new SceneDownlink();
        _downlink.Start();

        _scene = new WorldScene(1, mapId: 1, downlink: _downlink, lineIndex: 0);
        _scene.SetConfig(CombatConfig.Current);
        _sceneService = new SceneService(_scene);

        // 背压回路落点：网关 → SceneService.SetCongestion → SceneDownlink（降频）
        _sceneService.OnCongestion = _downlink.SetCongestion;

        // 回推路由落点：网关 → SceneService.EnterSceneAsync(带地址) → SceneDownlink（按地址发）
        _sceneService.OnRoute = _downlink.SetRoute;

        // 场景 → Base：经验 / 拾取 / 位置。
        // 统一走有界队列 + 固定 worker，避免每个事件一个 Task.Run 打爆线程池。
        var baseEgress = new BaseEgress(workerCount: 4, capacity: 8192);

        _scene.OnPlayerGainExp = (pid, exp, level, levelUp) =>
            baseEgress.Post(() => RpcClient.For("base").CallAsync(RpcMethod.GainExp,
                new RpcGainExpReq { Exp = exp, Level = level },
                2000, true, RpcCodec.MakeOpId(pid, 0, Trace.Next())));

        _scene.OnPlayerGainItem = (pid, tid, num, instId) =>
            baseEgress.Post(() => RpcClient.For("base").CallAsync(RpcMethod.AddItem,
                new RpcAddItemReq { Tid = tid, Num = num, InstanceId = instId, Reason = "monster_drop" },
                2000, true, RpcCodec.MakeOpId(pid, 0, Trace.Next())));

        _scene.OnPlayerLeft = (pid, mapId, x, z) =>
            baseEgress.Post(async () =>
            {
                // 两次调用必须用不同的 OpId：RpcServer 的幂等缓存按 OpId 去重，
                // 共用同一个 op 会让 Offline 命中 SavePosition 的结果而被吞掉。
                await RpcClient.For("base").CallAsync(RpcMethod.SavePosition,
                    new RpcSavePosReq { MapId = mapId, X = x, Z = z }, 2000, true,
                    RpcCodec.MakeOpId(pid, 0, Trace.Next())).ConfigureAwait(false);
                await RpcClient.For("base").CallAsync(RpcMethod.Offline,
                    new RpcOfflineReq { PlayerId = pid }, 2000, true,
                    RpcCodec.MakeOpId(pid, 0, Trace.Next())).ConfigureAwait(false);
            });

        _scheduler = new SceneScheduler(2, MmoConst.TickRate);
        _scheduler.Attach(_scene);
        _scheduler.Start();
        Log.Info($"[sched] {_scheduler.Describe()} active={_scheduler.ActiveLooperCount}/{_scheduler.LooperCount}");
        _scene.Startup();

        _rpc = new RpcServer("scene", port);
        Register();
        _rpc.Start();

        Log.Info($"[scene] 端口 {port}，方法 7 个，场景={_scene.Name}");
        Log.Info("================ 启动完成 ================");

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            while (true)
            {
                await System.Threading.Tasks.Task.Delay(5000).ConfigureAwait(false);

                // 统计循环绝不能因为一次异常就静默退出——否则日志停了会让人误判成"服务挂了"
                try
                {
                    Log.Info($"[downlink] {_downlink.Stats}  玩家={_scene.OnlinePlayers} 怪物={_scene.MonsterCount}");
                    foreach (var line in _downlink.ProfileLines(_scene.OnlinePlayers)) Log.Info(line);
                    Log.Info($"[frame] {_scene.FrameProfile()}");
                    Log.Info($"[egress] {baseEgress.Stats}");
                    Log.Info($"[metrics] {Metrics.SceneSnapshot()}| {Metrics.Snapshot()}");
                }
                catch (Exception ex)
                {
                    Log.Warn($"[stats] 统计输出失败：{ex.Message}");
                }
            }
        });

        using var stop = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Shutdown(); stop.Set(); };

        try
        {
            var reg = System.Runtime.InteropServices.PosixSignalRegistration.Create(
                System.Runtime.InteropServices.PosixSignal.SIGTERM,
                ctx => { ctx.Cancel = true; Shutdown(); stop.Set(); });
            stop.Wait();
            reg.Dispose();
        }
        catch (PlatformNotSupportedException)
        {
            stop.Wait();
        }

        return 0;
    }

    private static void Shutdown()
    {
        Log.Info("[scene] 正在关闭…");
        try { _rpc?.Dispose(); } catch { }
        try { _scheduler?.Dispose(); } catch { }
        try { _downlink?.Dispose(); } catch { }
        Log.Info("[scene] 关闭完成");
    }

    // =================================================================
    //  RPC
    // =================================================================

    private static void Register()
    {
        // 异步注册：EnterScene 要等场景 looper 处理完（最长 5 秒）。
        // 同步 GetResult 会占住线程池 worker；1200 人同时进图会把 worker 池打满，
        // 后续 Move/Attack 和 downlink 发送续体全部排不上队。
        _rpc.Register(RpcMethod.EnterScene, async env =>
        {
            var req = RpcCodec.Deserialize<RpcEnterSceneReq>(env.Payload);

            var snapshot = new Shared.Contracts.SpatialSnapshot
            {
                PlayerId = req.PlayerId,
                AccountId = req.AccountId,
                Name = req.Name,
                Level = req.Level,
                Hp = req.Hp,
                MaxHp = req.MaxHp,
                Mp = req.Mp,
                MaxMp = req.MaxMp,
                MapId = req.MapId,
                X = req.X,
                Z = req.Z,
            };

            // 带上网关的回推地址：多网关时推送要发回玩家实际连接的那一台。
            // 注意：EnterSceneAsync 在第一个 await 之前就会 Post 到场景邮箱，
            // 所以"进图"仍然排在后续 Move/Attack 的 Post 之前。
            var r = await _sceneService.EnterSceneAsync(snapshot, req.PushHost, req.PushPort)
                                            .ConfigureAwait(false);

            return Ok(new RpcEnterSceneResp
            {
                Code = r.Code,
                WorldId = r.WorldId,
                SceneId = r.SceneId,
                X = r.X,
                Z = r.Z,
            });
        });

        _rpc.Register(RpcMethod.LeaveScene, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcLeaveSceneReq>(env.Payload);
            _sceneService.LeaveScene(pid, (LeaveReason)req.Reason);
            return Ok(new RpcAck());
        });

        _rpc.Register(RpcMethod.MoveTo, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcMoveReq>(env.Payload);
            _sceneService.MoveTo(pid, req.X, req.Z);
            return Ok(new RpcAck());
        });

        _rpc.Register(RpcMethod.CastSkill, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcCastReq>(env.Payload);
            _sceneService.Cast(pid, req.SkillId, req.TargetWorldId);
            return Ok(new RpcAck());
        });

        _rpc.Register(RpcMethod.MeleeAttack, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcTargetReq>(env.Payload);
            _sceneService.Attack(pid, req.TargetWorldId);
            return Ok(new RpcAck());
        });

        _rpc.Register(RpcMethod.PickupDrop, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcTargetReq>(env.Payload);
            _sceneService.Pickup(pid, req.TargetWorldId);
            return Ok(new RpcAck());
        });

        _rpc.Register(RpcMethod.SetTargetId, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcTargetReq>(env.Payload);
            _sceneService.SetTarget(pid, req.TargetWorldId);
            return Ok(new RpcAck());
        });

        // 背压反馈：网关告知该玩家下行拥塞，这里让推送降频
        _rpc.Register(RpcMethod.SetCongestion, env =>
        {
            var req = RpcCodec.Deserialize<RpcCongestionReq>(env.Payload);
            _sceneService.SetCongestion(req.PlayerId, (byte)req.Level);
            return Ok(new RpcAck());
        });

        // 存活心跳：网关每 30 秒发一次，场景刷新 TTL，防止网关崩溃后留下幽灵
        _rpc.Register(RpcMethod.SceneTouch, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            _sceneService.Touch(pid);
            return Ok(new RpcAck());
        });
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}
