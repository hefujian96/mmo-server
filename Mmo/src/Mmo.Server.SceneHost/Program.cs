using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Game.Combat;
using Mmo.Game.Items;
using Mmo.Server.Scene;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using Mmo.Shared.Redis;

namespace Mmo.Server.SceneHost;

/// <summary>
/// Scene 进程。**一个进程可以托管多条线（多个 WorldScene）**，每条线一个 looper。
///
/// <para>
/// 为什么要多线：1 万 CCU 的单区 = 多张图/多条线；如果一行一条线一个进程，
/// 副本和野外会开出几十个进程。现在一个进程按 <c>MMO_SCENE_LINES=1:0,1:1,2:0</c>
/// 托管多条线，每条线有自己的单线程 looper（互不影响）。
/// </para>
///
/// <para>
/// 路由：网关的每个场景请求都带 <see cref="RpcEnvelope.SceneKey"/>（mapId&lt;&lt;32|lineId），
/// 这里按 key 找到对应的 WorldScene；不带 key 时退回第一条线（兼容旧网关）。
/// </para>
///
/// <para>
/// 注册：启动后每 2 秒向 Line 服务续约，上报 (SceneKey, Host, Port, Capacity, Players)，
/// 网关进图时据此分配线路。
/// </para>
/// </summary>
internal static class Program
{
    private sealed class SceneEntry
    {
        public long Key;
        public int MapId;
        public int LineId;
        public WorldScene Scene;
        public SceneService Service;
    }

    private static readonly Dictionary<long, SceneEntry> _scenes = new();

    private static SceneScheduler _scheduler;
    private static SceneDownlink _downlink;
    private static RpcServer _rpc;
    private static BaseEgress _baseEgress;
    private static volatile bool _shuttingDown;

    private static Task<T> EnqueueResult<T>(Func<Task<T>> run)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool accepted = _baseEgress.Post(async () =>
        {
            T outcome = default;
            try { outcome = await run(); }
            finally { completion.TrySetResult(outcome); }
        });
        return accepted ? completion.Task : null;
    }

    private static Task<PickupOutcome?> BeginPickup(PickupOrder order) => EnqueueResult<PickupOutcome?>(async () =>
    {
        string op = RpcCodec.MakeOpId(order.PlayerId, 0, Trace.Next());
        RpcEnvelope response;
        if (order.CommandId.StartsWith("rw-pick-", StringComparison.Ordinal))
        {
            var request = new RpcGrantRewardReq { Tid = order.Tid, Num = order.Num, Reason = "monster_drop" };
            var reserved = await RpcClient.For("data").CallAsync(RpcMethod.DataReservePickup, request, 1500,
                opId: op, commandId: order.CommandId);
            if (reserved.Code != 0) return null;
            response = await RpcClient.For("base").SubmitAsync(RpcMethod.GrantReward, request, op,
                order.CommandId, order.Retry, 2000);
        }
        else
        {
            var request = new RpcAddItemReq { Tid = order.Tid, Num = order.Num, Reason = "monster_drop" };
            response = await RpcClient.For("base").SubmitAsync(RpcMethod.PickupGrant, request, op,
                order.CommandId, order.Retry, 2000);
        }
        if (response.Code != 0) return null;
        var ack = RpcCodec.Deserialize<RpcAck>(response.Payload);
        return new PickupOutcome(ack.Code, ack.InstanceId);
    });

    private static Task<RpcProgressResult> BeginExperience(ExperienceOrder order) => EnqueueResult(async () =>
    {
        var response = await RpcClient.For("base").SubmitAsync(RpcMethod.GainExp, new RpcGainExpReq { Exp = order.Exp },
            RpcCodec.MakeOpId(order.PlayerId, 0, order.CommandId), order.CommandId, order.Retry, 2000);
        return response.Code == 0 ? RpcCodec.Deserialize<RpcProgressResult>(response.Payload) : null;
    });

    private static string _advertiseHost;
    private static int _scenePort;
    private static int _capacity;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        _scenePort = args.Length > 0 ? int.Parse(args[0]) : EnvInt("MMO_SCENE_PORT", 7202);
        _advertiseHost = Env("MMO_ADVERTISE_HOST", "127.0.0.1");
        _capacity = EnvInt("MMO_SCENE_CAPACITY", 1500);

        Log.Info("================ Scene 启动 ================");

        ItemIdGen.Configure(2);
        var itemsPath = ItemConfig.FindDefaultFile(baseDir);
        if (itemsPath != null) ItemConfig.Current = ItemConfig.LoadFromFile(itemsPath) ?? ItemConfig.Empty;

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

        // 场景 → Base 的出口：经验 / 拾取 / 位置（所有线共用，有界队列 + 固定 worker）
        _baseEgress = new BaseEgress(workerCount: 4, capacity: 8192);

        // 解析本进程托管的线：MMO_SCENE_LINES=1:0,1:1,2:0
        var lines = ParseLines(Env("MMO_SCENE_LINES", "1:0"));
        var dedicated = Env("MMO_SCENE_DEDICATED_LINES", "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var hosted = lines.Select(line => $"{line.mapId}:{line.lineId}").ToHashSet();
        if (!dedicated.IsSubsetOf(hosted)) throw new InvalidOperationException("Dedicated line is not hosted by this scene");
        int loopers = EnvInt("MMO_LOOPER", 2);
        int required = dedicated.Count + (dedicated.Count < hosted.Count ? 1 : 0);
        if (required > loopers) throw new InvalidOperationException($"MMO_LOOPER must be at least {required}");
        int idx = 0;
        foreach (var (mapId, lineId) in lines)
        {
            long key = ((long)mapId << 32) | (uint)lineId;

            var scene = new WorldScene(idx + 1, mapId: mapId, downlink: _downlink, lineIndex: lineId)
            {
                Capacity = Math.Max(1, _capacity)
            };
            scene.SetConfig(CombatConfig.Current);
            var svc = new SceneService(scene);

            svc.OnRoute = _downlink.SetRoute;

            scene.BeginExperience = BeginExperience;

            scene.BeginPickup = BeginPickup;

            scene.OnPlayerLeft = (pid, map, x, z, epoch) =>
                _baseEgress.Post(async () =>
                {
                    if (!await PlayerSessions.Live.ReleaseRouteAsync(pid, epoch).ConfigureAwait(false)) return;
                    var saved = await RpcClient.For("base").CallAsync(RpcMethod.SavePosition,
                        new RpcSavePosReq { MapId = map, X = x, Z = z }, 2000, true,
                        RpcCodec.MakeOpId(pid, 0, Trace.Next()), sessionEpoch: epoch).ConfigureAwait(false);
                    var offline = await RpcClient.For("base").CallAsync(RpcMethod.Offline,
                        new RpcOfflineReq { PlayerId = pid }, 2000, true,
                        RpcCodec.MakeOpId(pid, 0, Trace.Next()), sessionEpoch: epoch).ConfigureAwait(false);
                    if (saved.Code != 0 || offline.Code != 0)
                        throw new InvalidOperationException($"离线回包异常 pid={pid} save={saved.Code} offline={offline.Code}");
                });

            _scenes[key] = new SceneEntry
            {
                Key = key,
                MapId = mapId,
                LineId = lineId,
                Scene = scene,
                Service = svc,
            };

            Log.Info($"[scene] 托管 line map={mapId} line={lineId} key=0x{key:X} sceneId={idx + 1}");
            idx++;
        }

        _scheduler = new SceneScheduler(loopers, MmoConst.TickRate);
        bool Exclusive(SceneEntry entry) => dedicated.Contains($"{entry.MapId}:{entry.LineId}");
        foreach (var e in _scenes.Values.OrderByDescending(Exclusive)) _scheduler.Attach(e.Scene, Exclusive(e));
        _scheduler.Start();
        Log.Info($"[sched] {_scheduler.Describe()} active={_scheduler.ActiveLooperCount}/{_scheduler.LooperCount} lines={_scenes.Count}");

        foreach (var e in _scenes.Values) e.Scene.Startup();

        _rpc = new RpcServer("scene", _scenePort);
        Register();
        _rpc.Start();

        Log.Info($"[scene] 端口 {_scenePort} 运行 {_scenes.Count} 条线 capacity={_capacity} advertise={_advertiseHost}");
        Log.Info("================ 启动完成 ================");
        // 自测钩子：MMO_SCENE_SHUTDOWN_AFTER_MS=3000 时走一次**优雅关闭**（摘线路→停 RPC→停调度→排空 egress），
        // 用于验证停服排空；线上不设置该变量时行为不变。
        int autoShutdownMs = EnvInt("MMO_SCENE_SHUTDOWN_AFTER_MS", 0);
        if (autoShutdownMs > 0)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(autoShutdownMs).ConfigureAwait(false);
                Log.Info($"[scene] 自动关闭（自测钩子 {autoShutdownMs}ms）");
                Shutdown();
                Environment.Exit(0);
            });
        }

        // 向 Line 服务注册 + 续约（每 2 秒）
        _ = Task.Run(async () =>
        {
            while (!_shuttingDown)
            {
                try
                {
                    foreach (var e in _scenes.Values)
                    {
                        await RpcClient.For("line").CallAsync(RpcMethod.LineRegister, new RpcLineRegisterReq
                        {
                            SceneKey = e.Key,
                            MapId = e.MapId,
                            LineId = e.LineId,
                            Host = _advertiseHost,
                            Port = _scenePort,
                            Capacity = _capacity,
                            Players = e.Scene.OnlinePlayers,
                        }, 1500, idempotent: false, opId: "").ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"[line] 注册失败（Line 服务未启动？）：{ex.Message}");
                }

                await Task.Delay(2000).ConfigureAwait(false);
            }
        });

        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(5000).ConfigureAwait(false);

                try
                {
                    int total = _scenes.Values.Sum(e => e.Scene.OnlinePlayers);
                    int monsters = _scenes.Values.Sum(e => e.Scene.MonsterCount);

                    Log.Info($"[downlink] {_downlink.Stats}  玩家={total} 怪物={monsters} 线={_scenes.Count}");
                    foreach (var line in _downlink.ProfileLines(total)) Log.Info(line);

                    foreach (var e in _scenes.Values)
                    {
                        string window = e.Scene.Performance.ReadAndReset(out bool overloaded);
                        string frame = $"[frame] map={e.MapId} line={e.LineId} {window} {e.Scene.FrameProfile()}";
                        if (overloaded) Log.Warn(frame);
                        else Log.Info(frame);
                    }

                    Log.Info($"[rpc] {_rpc.Stats}");
                    Log.Info($"[egress] {_baseEgress.Stats}");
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

    private static List<(int mapId, int lineId)> ParseLines(string spec)
    {
        var list = new List<(int, int)>();
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split(':');
            int map = kv.Length > 0 && int.TryParse(kv[0], out int m) ? m : 1;
            int line = kv.Length > 1 && int.TryParse(kv[1], out int l) ? l : 0;
            list.Add((map, line));
        }

        if (list.Count == 0) list.Add((1, 0));
        return list;
    }

    private static string Env(string name, string def)
        => Environment.GetEnvironmentVariable(name) ?? def;

    private static int EnvInt(string name, int def)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) && v > 0 ? v : def;

    private static void Shutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        Log.Info("[scene] 正在关闭…");

        // ① 先摘线路：网关立刻停止把新玩家分配到本进程（不等 15s TTL）
        try { UnregisterLinesAsync().GetAwaiter().GetResult(); } catch (Exception ex) { Log.Warn($"[line] 摘除线路失败：{ex.Message}"); }

        // ② 封闭入口，让 looper 继续消费已入队的指令与在途回执，再提交在线角色的位置。
        try { _rpc?.Dispose(); } catch { }
        var scenes = _scenes.Values.Select(e => e.Scene).ToArray();
        var drained = Task.WhenAll(scenes.Select(s => s.BeginDrain()));
        if (!drained.Wait(TimeSpan.FromSeconds(12)))
            foreach (var scene in scenes)
                if (!scene.Drained) Log.Error($"[scene] 排空超时 {scene.Name} {scene.DrainStatus}");
        try { _scheduler?.Dispose(); } catch { }

        // ③ 排空场景 → Base 的关键回调（经验/位置/拾取），最多等 5 秒
        try
        {
            int left = _baseEgress.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (left > 0) Log.Error($"[scene] BaseEgress 未排空，剩余 {left} 条（停服丢失风险）");
            else Log.Info($"[scene] BaseEgress 已排空 {_baseEgress.Stats}");
        }
        catch (Exception ex) { Log.Warn($"[scene] 排空 BaseEgress 失败：{ex.Message}"); }

        // ④ 最后停下行（把已编码的包尽力发出去）
        try { _downlink?.Dispose(); } catch { }

        Log.Info("[scene] 关闭完成");
    }

    /// <summary>向 Line 摘除本进程托管的所有线路（停服时调用，失败可忽略）。</summary>
    private static async Task UnregisterLinesAsync()
    {
        foreach (var e in _scenes.Values)
        {
            try
            {
                await RpcClient.For("line").CallAsync(RpcMethod.LineUnregister, new RpcLineUnregisterReq
                {
                    SceneKey = e.Key,
                    Host = _advertiseHost,
                    Port = _scenePort,
                }, 1000, idempotent: false, opId: "").ConfigureAwait(false);
            }
            catch (Exception ex) { Log.Warn($"[line] 摘除 key=0x{e.Key:X} 失败：{ex.Message}"); }
        }
    }

    // =================================================================
    //  RPC
    // =================================================================

    /// <summary>按 SceneKey 找到目标线；仅旧网关不带 key 时回退第一条。</summary>
    private static SceneService Resolve(RpcEnvelope env)
    {
        if (env.SceneKey == 0) return _scenes.Values.First().Service;
        if (_scenes.TryGetValue(env.SceneKey, out var e)) return e.Service;
        throw new InvalidOperationException($"Unknown SceneKey {env.SceneKey}");
    }

    private static void Register()
    {
        // 异步注册：EnterScene 要等场景 looper 处理完（最长 5 秒）。
        _rpc.Register(RpcMethod.EnterScene, async env =>
        {
            var req = RpcCodec.Deserialize<RpcEnterSceneReq>(env.Payload);

            if (env.SessionEpoch <= 0 || req.PlayerId != RpcCodec.PidOf(env.OpId) ||
                string.IsNullOrWhiteSpace(req.PushHost) || req.PushPort <= 0)
                return Ok(new RpcEnterSceneResp { Code = ErrorCode.InvalidParam });
            var address = await PlayerSessions.Live.RouteAsync(req.PlayerId, env.SessionEpoch).ConfigureAwait(false);
            if (address == null || address.SceneKey != env.SceneKey || address.MapId != req.MapId ||
                address.Port != _scenePort || address.Host != _advertiseHost)
                return Ok(new RpcEnterSceneResp { Code = ErrorCode.NoPermission });

            var snapshot = new Shared.Contracts.SpatialSnapshot
            {
                PlayerId = req.PlayerId,
                AccountId = req.AccountId,
                Name = req.Name,
                Level = req.Level,
                Exp = req.Exp,
                Hp = req.Hp,
                MaxHp = req.MaxHp,
                Mp = req.Mp,
                MaxMp = req.MaxMp,
                MapId = req.MapId,
                X = req.X,
                Z = req.Z,
            };

            var r = await Resolve(env).EnterSceneAsync(snapshot, req.PushHost, req.PushPort, env.SceneKey, env.SessionEpoch)
                                     .ConfigureAwait(false);

            return Ok(new RpcEnterSceneResp
            {
                Code = r.Code,
                WorldId = r.WorldId,
                SceneId = r.SceneId,
                X = r.X,
                Z = r.Z,
                Hp = r.Hp, MaxHp = r.MaxHp, Mp = r.Mp, MaxMp = r.MaxMp,
            });
        });

        _rpc.Register(RpcMethod.LeaveScene, async env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            if (!await PlayerSessions.Live.IsCurrentAsync(pid, env.SessionEpoch).ConfigureAwait(false)) return Ack();
            var req = RpcCodec.Deserialize<RpcLeaveSceneReq>(env.Payload);
            Resolve(env).LeaveScene(pid, (LeaveReason)req.Reason, env.SceneKey, env.SessionEpoch);
            return Ack();
        });

        _rpc.Register(RpcMethod.MoveTo, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcMoveReq>(env.Payload);
            Resolve(env).MoveTo(pid, req.X, req.Z, env.SceneKey, env.SessionEpoch);
            return Ack();
        });

        _rpc.Register(RpcMethod.CastSkill, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcCastReq>(env.Payload);
            return Resolve(env).TryCast(pid, req.SkillId, req.TargetWorldId, env.SceneKey, env.SessionEpoch) ? Ack() : new RpcEnvelope { Code = 503, Error = "scene busy" };
        });

        _rpc.Register(RpcMethod.MeleeAttack, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcTargetReq>(env.Payload);
            Resolve(env).Attack(pid, req.TargetWorldId, env.SceneKey, env.SessionEpoch);
            return Ack();
        });

        _rpc.Register(RpcMethod.PickupDrop, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcTargetReq>(env.Payload);
            return Resolve(env).TryPickup(pid, req.TargetWorldId, env.SceneKey, env.SessionEpoch) ? Ack() : new RpcEnvelope { Code = 503, Error = "scene busy" };
        });

        _rpc.Register(RpcMethod.SetTargetId, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcTargetReq>(env.Payload);
            Resolve(env).SetTarget(pid, req.TargetWorldId, env.SceneKey, env.SessionEpoch);
            return Ack();
        });

        _rpc.Register(RpcMethod.SetCongestion, env =>
        {
            var req = RpcCodec.Deserialize<RpcCongestionReq>(env.Payload);
            Resolve(env).SetCongestion(req.PlayerId, (byte)req.Level, env.SceneKey, env.SessionEpoch);
            return Ack();
        });

        _rpc.Register(RpcMethod.SceneTouch, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            Resolve(env).Touch(pid, env.SceneKey, env.SessionEpoch);
            return Ack();
        });
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };

    /// <summary>
    /// 单向请求的空回执：payload 是共享的空数组，不序列化。
    /// 正常情况下这些方法根本不会回包（请求带 OneWay），这里只兼容"老网关用请求-响应"的调用。
    /// </summary>
    private static RpcEnvelope Ack() => new() { Code = 0, Payload = Array.Empty<byte>() };
}
