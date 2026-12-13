using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Core.Timing;
using Mmo.Game.Combat;
using Mmo.Game.Players;
using Mmo.Game.World;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Scene;

/// <summary>场景内部消息类型。</summary>
public static class SceneMsgKind
{
    public const int PlayerEnter = 1;
    public const int PlayerLeave = 2;
    public const int PlayerMove = 3;

    // ---- 战斗 ----
    public const int CastSkill = 4;
    public const int MeleeAttack = 5;
    public const int Pickup = 6;
    public const int SetTarget = 7;

    /// <summary>启动完成：让场景在 looper 线程上做初始化（刷怪）。</summary>
    public const int Startup = 100;

    /// <summary>玩家存活心跳（网关定期投递）。</summary>
    public const int Touch = 101;
    public const int Congestion = 102;
}

public sealed class EnterPayload
{
    public SpatialSnapshot Snapshot;
    public Action BindRoute;
    public TaskCompletionSource<EnterSceneResult> Tcs;
}

public sealed class MovePayload
{
    public float X;
    public float Z;
}

public sealed class CastPayload
{
    public int SkillId;
    public long TargetWorldId;
}

public sealed class TargetPayload
{
    public long TargetWorldId;
}

/// <summary>
/// 世界场景（Cell 侧）。持有空间态，单线程运行。
/// <para>
/// 所有状态只在 Tick/Handle 里改，外部只能 Post。这是整个架构的地基。
/// </para>
/// </summary>
public sealed partial class WorldScene : SceneActor
{
    private readonly AoiGrid _grid = new();
    private readonly Dictionary<long, PlayerEntity> _players = new();

    /// <summary>worldId → node，O(1) 查找。</summary>
    private readonly Dictionary<long, AoiNode> _nodeIndex = new();

    private readonly List<AoiNode> _nodeBuf = new();
    private readonly List<long> _observerBuf = new();
    private readonly List<long> _idBuf = new();
    private readonly List<TimerEntry> _dueBuf = new();

    private readonly SceneDownlink _downlink;
    private readonly SceneDownlink.SceneBuffer _buffer;
    private readonly int _mapId;
    private long _nextWorldId;

    private float _frameDeltaMs = 1000f / MmoConst.TickRate;
    private long _lastTickMs;

    /// <summary>玩家离开场景时回调（用于把位置写回 Base）。</summary>
    public Func<long, int, float, float, long, bool> OnPlayerLeft;


    public int MapId => _mapId;
    public int PlayerCount => _players.Count;
    public int Capacity { get; init; } = int.MaxValue;

    public WorldScene(int sceneId, int mapId, SceneDownlink downlink) : this(sceneId, mapId, downlink, 1)
    {
    }

    public WorldScene(int sceneId, int mapId, SceneDownlink downlink, int lineIndex)
    {
        Id = sceneId;
        Name = $"map{mapId}-line{lineIndex}";
        _mapId = mapId;
        _downlink = downlink;
        _buffer = downlink.CreateBuffer();
        _nextWorldId = sceneId * 1_000_000 + 1;
        _rng = new XorShiftRandom((ulong)sceneId * 7919UL + 17UL);
    }

    private readonly IRandom _rng;

    // ---------------------------------------------------------------- 邮箱

    protected override void Handle(in SceneMessage msg)
    {
        long t0 = Stopwatch.GetTimestamp();
        HandleCore(in msg);
        _secTicks[7] += Stopwatch.GetTimestamp() - t0;
    }

    /// <summary>真正的消息分发（被 <see cref="Handle"/> 包一层计时）。</summary>
    private void HandleCore(in SceneMessage msg)
    {
        // 在地图线程出队时验证版本，连已经入队的旧心跳也不能延长新实体寿命。
        if (msg.Kind != SceneMsgKind.PlayerEnter && msg.Kind != SceneMsgKind.Startup)
        {
            if (!_players.TryGetValue(msg.PlayerId, out var owner) || owner.SessionEpoch != msg.SessionEpoch)
                return;
            TouchPlayer(msg.PlayerId);
        }

        switch (msg.Kind)
        {
            case SceneMsgKind.PlayerEnter:
                HandleEnter((EnterPayload)msg.Payload, msg.SessionEpoch);
                break;

            case SceneMsgKind.Congestion:
                _downlink.SetCongestion(msg.PlayerId, (byte)msg.Payload);
                break;

            case SceneMsgKind.PlayerLeave:
            {
                var reason = msg.Payload is LeaveReason r ? r : LeaveReason.Logout;
                HandleLeave(msg.PlayerId, reason);
                break;
            }

            case SceneMsgKind.PlayerMove:
            {
                var payload = (MovePayload)msg.Payload;
                HandleMove(msg.PlayerId, payload.X, payload.Z);
                break;
            }

            // ---- 战斗 ----
            case SceneMsgKind.CastSkill:
            {
                var payload = (CastPayload)msg.Payload;
                HandleCastRequest(msg.PlayerId, payload.SkillId, payload.TargetWorldId);
                break;
            }

            case SceneMsgKind.MeleeAttack:
            {
                var payload = (TargetPayload)msg.Payload;
                HandleMeleeRequest(msg.PlayerId, payload.TargetWorldId);
                break;
            }

            case SceneMsgKind.Pickup:
            {
                var payload = (TargetPayload)msg.Payload;
                HandlePickup(msg.PlayerId, payload.TargetWorldId);
                break;
            }

            case SceneMsgKind.Startup:
                SpawnFromConfig();
                break;

            case SceneMsgKind.Touch:
                break;

            case SceneMsgKind.SetTarget:
            {
                var payload = (TargetPayload)msg.Payload;
                if (_players.TryGetValue(msg.PlayerId, out var p))
                    p.TargetWorldId = payload.TargetWorldId;
                break;
            }
        }
    }

    // ---------------------------------------------------------------- 进入

    private void HandleEnter(EnterPayload payload, long sessionEpoch)
    {
        if (payload.Tcs?.Task.IsCompleted == true) return;
        var snap = payload.Snapshot;

        if (_players.TryGetValue(snap.PlayerId, out var existing))
        {
            // 同场景重复进图 = 幂等：**不删不建、WorldId 不变**。
            // 旧实现是 RemoveInternal + 重建，导致：
            //   ① WorldId 变化 → 旧 WorldId 的在途消息变成"未知实体"；
            //   ② 观察者收到一次 Leave + 一次 Enter（同一个人"闪一下"）；
            //   ③ 客户端超时重试会把已经站着的角色重建一遍。
            // 这里只给本人重发一次视野快照（客户端按 WorldId 幂等追加），然后直接返回原 WorldId。
            if (sessionEpoch < existing.SessionEpoch)
            {
                payload.Tcs?.TrySetResult(new EnterSceneResult { Code = ErrorCode.AlreadyOnline });
                return;
            }
            if (existing.SessionEpoch != sessionEpoch)
            {
                _buffer.ClearPlayer(snap.PlayerId);
                _downlink.SetCongestion(snap.PlayerId, 0);
                existing.SessionEpoch = sessionEpoch;
                if (snap.Level > existing.Level || (snap.Level == existing.Level && snap.Exp > existing.Exp))
                {
                    existing.Level = snap.Level;
                    existing.Exp = snap.Exp;
                    existing.ExpNext = DamagePipeline.ExpToNext(existing.Level);
                    existing.RecalcStats();
                }
            }
            TouchPlayer(snap.PlayerId);
            payload.BindRoute?.Invoke();
            ResendEnterSnapshot(existing);
            payload.Tcs?.TrySetResult(new EnterSceneResult
            {
                Code = ErrorCode.Ok,
                WorldId = existing.WorldId,
                SceneId = Id,
                X = existing.X,
                Z = existing.Z,
                Hp = existing.Hp, MaxHp = existing.MaxHp, Mp = existing.Mp, MaxMp = existing.MaxMp,
            });
            return;
        }

        if (_players.Count >= Capacity)
        {
            payload.Tcs?.TrySetResult(new EnterSceneResult { Code = ErrorCode.SceneFull });
            return;
        }
        if (snap.AccountId <= 0 || snap.MaxHp <= 0)
        {
            payload.Tcs?.TrySetResult(new EnterSceneResult { Code = ErrorCode.PlayerNotFound });
            return;
        }
        payload.BindRoute?.Invoke();

        var node = new AoiNode
        {
            WorldId = _nextWorldId++,
            Kind = EntityKind.Player,
            X = snap.X,
            Z = snap.Z,
        };

        var p = new PlayerEntity
        {
            PlayerId = snap.PlayerId,
            SessionEpoch = sessionEpoch,
            AccountId = snap.AccountId,
            WorldId = node.WorldId,
            Name = snap.Name,
            Level = snap.Level,
            Exp = snap.Exp,
            Node = node,
            Hp = snap.Hp,
            MaxHp = snap.MaxHp,
            Mp = snap.Mp,
            MaxMp = snap.MaxMp,
            TargetX = snap.X,
            TargetZ = snap.Z,
            Moving = false,
            BaseSpeed = MmoConst.PlayerSpeed,
            Combat = CombatState.Idle,
            Auras = new AuraContainer(Config),
            ExpNext = DamagePipeline.ExpToNext(snap.Level),
            LastSeenMs = Environment.TickCount64,
            SpawnX = snap.X,
            SpawnZ = snap.Z,
        };
        p.Auras.Owner = p;
        p.RecalcStats();
        node.Entity = p;

        _players[p.PlayerId] = p;
        _grid.Insert(node);
        _nodeIndex[node.WorldId] = node;

        // 1) 给新玩家：视野内所有实体的全量快照
        var view = new List<EntityView>();
        _grid.Query9(node, _nodeBuf);
        foreach (var n in _nodeBuf)
        {
            if (n.WorldId == p.WorldId) continue;
            view.Add(BuildView(n));
            p.ViewSet.Add(n.WorldId);

            // 逆向索引：我看见了 X，那么 X 的观察者里有我
            if (n.Entity is PlayerEntity x) x.Observers.Add(p);
        }

        _downlink.Send(p.PlayerId, Msg.ResEnterAOI, new ResEnterAOI { Entities = view.ToArray() });

        // 2) 给视野内的其他玩家：新实体进来了
        var enterView = BuildView(node);
        FillObservers(node, _obsAfter);
        foreach (var pid in _obsAfter)
        {
            SendEntityEnter(pid, node.WorldId, enterView);

            // 这些人能看见我（存实体引用，广播时直接读坐标）
            if (_players.TryGetValue(pid, out var observer)) p.Observers.Add(observer);
        }

        Log.Info($"[{Name}] enter player={p.PlayerId} world={p.WorldId} pos=({p.X:F1},{p.Z:F1}) observers={_obsAfter.Count} selfView={view.Count} total={_players.Count}");

        if (payload.Tcs?.TrySetResult(new EnterSceneResult
        {
            Code = ErrorCode.Ok,
            WorldId = p.WorldId,
            SceneId = Id,
            X = p.X,
            Z = p.Z,
            Hp = p.Hp, MaxHp = p.MaxHp, Mp = p.Mp, MaxMp = p.MaxMp,
        }) == false)
            RemoveInternal(p, LeaveReason.Timeout, notify: true);
    }

    /// <summary>
    /// 重进图时给本人重发一次视野快照。不改 WorldId / ViewSet / 观察者集合——
    /// 客户端按 WorldId 幂等追加，收到重复实体不会重复创建。
    /// </summary>
    private void ResendEnterSnapshot(PlayerEntity p)
    {
        var view = new List<EntityView>();

        _grid.Query9(p.Node, _nodeBuf);
        for (int i = 0; i < _nodeBuf.Count; i++)
        {
            var n = _nodeBuf[i];
            if (n.WorldId == p.WorldId) continue;
            view.Add(BuildView(n));
        }

        _downlink.Send(p.PlayerId, Msg.ResEnterAOI, new ResEnterAOI { Entities = view.ToArray() });

        Log.Info($"[{Name}] enter 重复(幂等) player={p.PlayerId} world={p.WorldId} view={view.Count}");
    }

    // ---------------------------------------------------------------- 移动

    private void HandleMove(long playerId, float x, float z)
    {
        if (!_players.TryGetValue(playerId, out var p)) return;

        if (!CombatRules.CanMove(p.Combat))
        {
            // 读条中移动 = 打断
            if (p.Combat == CombatState.Casting) InterruptCast(p, CastInterruptReason.Moved);
            Metrics.MoveReject();
            return;
        }

        if (float.IsNaN(x) || float.IsNaN(z) ||
            MathF.Abs(x) > MmoConst.MapHalfSize || MathF.Abs(z) > MmoConst.MapHalfSize)
        {
            Metrics.MoveReject();
            return;
        }

        p.TargetX = x;
        p.TargetZ = z;
        p.Moving = true;
    }

    // ---------------------------------------------------------------- 离开

    private void HandleLeave(long playerId, LeaveReason reason)
    {
        if (!_players.TryGetValue(playerId, out var p)) return;
        RemoveInternal(p, reason, notify: true);
    }

    private readonly Dictionary<long, (long Epoch, LeaveReason Reason)> _deferredLeaves = new();

    private void RemoveInternal(PlayerEntity p, LeaveReason reason, bool notify)
    {
        if (OnPlayerLeft?.Invoke(p.PlayerId, _mapId, p.X, p.Z, p.SessionEpoch) == false)
        {
            if (_deferredLeaves.TryAdd(p.PlayerId, (p.SessionEpoch, reason)))
                Log.Warn($"[{Name}] 离线出口满，下一帧重试 pid={p.PlayerId} epoch={p.SessionEpoch}");
            return;
        }
        _deferredLeaves.Remove(p.PlayerId);
        if (notify)
        {
            var leave = new ResEntityLeave { WorldId = p.WorldId };
            FillObservers(p.Node, _obsAfter);
            foreach (var pid in _obsAfter)
                SendEntityLeave(pid, p.WorldId, leave);
        }

        // 我视野里的玩家，从他们的观察者集合里去掉我。
        // 不做的话，他们之后还会给"已离开的玩家" StageMove，反过来给他建 outbox（内存与无效计算）。
        foreach (var wid in p.ViewSet)
        {
            if (FindPlayerByWorldId(wid) is PlayerEntity seen)
                seen.Observers.Remove(p);
        }

        _grid.Remove(p.Node);
        _nodeIndex.Remove(p.WorldId);
        _players.Remove(p.PlayerId);
        _buffer.ClearPlayer(p.PlayerId);
        _downlink.ClearRoute(p.PlayerId);
        p.ViewSet.Clear();
        p.Observers.Clear();
        p.Auras?.Clear();

        Log.Info($"[{Name}] leave player={p.PlayerId} reason={reason} total={_players.Count}");
    }

    // ---------------------------------------------------------------- Tick

    public override void Tick(long nowMs)
    {
        // 帧内分段计时（只统计，不影响逻辑）：0=total 1=sweep 2=timers 3=move 4=combat 5=bcast 6=down
        long tFrame = Stopwatch.GetTimestamp();
        long tMark = tFrame;
        long allocStart = GC.GetAllocatedBytesForCurrentThread();

        Frame++;
        if (!_draining && _deferredLeaves.Count > 0)
        {
            int budget = 64;
            foreach (var (pid, leave) in _deferredLeaves)
            {
                if (!_players.TryGetValue(pid, out var player) || player.SessionEpoch != leave.Epoch)
                    _deferredLeaves.Remove(pid);
                else RemoveInternal(player, leave.Reason, notify: true);
                if (--budget == 0) break;
            }
        }
        ResolvePickups(nowMs);
        ResolveExperience(nowMs);
        if (_draining)
        {
            DrainFrame();
            return;
        }

        // 用真实时钟算本帧步长：进程被挂起/调度延迟时不会让角色瞬移一大步
        if (_lastTickMs != 0)
        {
            long delta = nowMs - _lastTickMs;
            _frameDeltaMs = delta > 0 && delta <= 200
                ? delta
                : 1000f / MmoConst.TickRate;
        }
        _lastTickMs = nowMs;

        // 0) 幽灵清理：网关崩溃后没人再 Touch，超过 TTL 就移除
        if (Frame % MmoConst.PlayerTimeoutScanEveryNTick == 0)
            SweepTimeouts();
        MarkSection(1, ref tMark);

        // 1) 定时器（读条结束等）
        _timers.Collect(Frame, _dueBuf);
        for (int i = 0; i < _dueBuf.Count; i++)
        {
            var t = _dueBuf[i];
            if (_players.TryGetValue(t.OwnerId, out var owner) && owner.Generation == t.Generation)
                HandleTimer(owner, t);
        }
        MarkSection(2, ref tMark);

        // 2) 推进玩家移动
        bool anyMoved = false;
        foreach (var p in _players.Values)
        {
            if (!p.Moving) continue;
            StepMove(p, nowMs);
            if (p.Moving) anyMoved = true;
        }
        MarkSection(3, ref tMark);

        // 3) 战斗/怪物/掉落
        CombatTick(nowMs, ref anyMoved);
        MarkSection(4, ref tMark);

        // 4) 位置采样：自己 10Hz 校正；其他玩家写入 outbox（10Hz）
        if (anyMoved && Frame % MmoConst.BroadcastEveryNTick == 0)
            BroadcastPositions();
        MarkSection(5, ref tMark);

        // 5) 聚合边界：每 100ms 给每个玩家打一个状态包 + 一个战斗表现包
        if (Frame % MmoConst.AggregateEveryNTick == 0)
        {
            _buffer.FlushStates((uint)Frame);
            _buffer.FlushCombat();
        }
        MarkSection(6, ref tMark);

        // 6) 观察者集合一致性自检（每 1 秒抽样 1/32 玩家，用 Query9 复算真值；约 32 秒覆盖全量）
        if (Frame % 20 == 0) CheckObservers();

        // 7) 密度统计（每秒一次，供日志线程读）
        if (Frame % 20 == 0) UpdateDensityStats();
        MarkSection(8, ref tMark);

        _secTicks[0] += Stopwatch.GetTimestamp() - tFrame;
        Interlocked.Add(ref Metrics.AllocSceneThread, GC.GetAllocatedBytesForCurrentThread() - allocStart);
    }

    // ================================================================
    //  帧内分段计时
    // ================================================================

    private readonly long[] _secTicks = new long[9];
    private readonly long[] _secPrev = new long[9];

    private int _obsCheckRound;
    private long _obsMismatch;
    private long _obsChecks;
    private long _prevObsMismatch;

    // 密度统计（场景线程每秒刷新，日志线程只读）
    private int _statMoving;
    private int _statObsAvg;
    private int _statViewAvg;
    private long _secPrevFrame;
    private long _secPrevProfileTicks = Stopwatch.GetTimestamp();
    private double _secPrevCpuMs;
    private double _secPrevGcMs;

    // GC 诊断：分配速率（MB/s）与各代回收次数（每窗口）
    private long _prevAllocBytes;
    private int _prevGc0, _prevGc1, _prevGc2;
    private long _prevAllocScene, _prevAllocFlusher, _prevAllocSender;
    private static readonly Process SelfProcess = Process.GetCurrentProcess();
    private readonly object _secLock = new();

    private void MarkSection(int index, ref long mark)
    {
        long now = Stopwatch.GetTimestamp();
        _secTicks[index] += now - mark;
        mark = now;
    }

    /// <summary>每秒刷新一次密度统计（moving / 平均观察者 / 平均视野），日志线程只读字段。</summary>
    private void UpdateDensityStats()
    {
        int n = _players.Count;
        if (n == 0)
        {
            _statMoving = 0;
            _statObsAvg = 0;
            _statViewAvg = 0;
            _lodPressure = 0;
            return;
        }

        int moving = 0, obs = 0, view = 0;
        foreach (var p in _players.Values)
        {
            if (p.Moving) moving++;
            obs += p.Observers.Count;
            view += p.ViewSet.Count;
        }

        _statMoving = moving;
        _statObsAvg = obs / n;
        _statViewAvg = view / n;

        // 自适应 LOD 压力档：平均观察者数就是"同屏密度"的直接读数。
        // 0=正常(10/5/2Hz) 1=拥挤(10/3.3/1.4Hz) 2=极挤(10/2.5/1Hz)
        _lodPressure = _statObsAvg >= 220 ? 2 : _statObsAvg >= 150 ? 1 : 0;
    }

    /// <summary>
    /// 观察者集合一致性自检：每 2 秒抽样 1/64 的玩家，用 Query9 复算"谁能看见我"，
    /// 与增量维护的 <see cref="PlayerEntity.Observers"/> 比对；不一致就计数并按真值修复。
    /// <para>
    /// 这是 Phase 1 的安全网：漏一条更新会导致某玩家在别人屏幕上"冻结"，
    /// 而这种 bug 靠压测肉眼很难发现。
    /// </para>
    /// </summary>
    private void CheckObservers()
    {
        if (_players.Count == 0) return;

        int bucket = _obsCheckRound++ & 31;

        foreach (var p in _players.Values)
        {
            if ((int)(p.PlayerId & 31) != bucket) continue;

            _grid.Query9(p.Node, _nodeBuf);
            _viewScratch.Clear();
            for (int i = 0; i < _nodeBuf.Count; i++)
            {
                var n = _nodeBuf[i];
                if (n.Kind == EntityKind.Player) _viewScratch.Add(((PlayerEntity)n.Entity).PlayerId);
            }

            _obsChecks++;

            int diff = 0;
            foreach (var pid in _viewScratch)
            {
                if (!_players.TryGetValue(pid, out var e) || !p.Observers.Contains(e)) diff++;
            }
            foreach (var o in p.Observers)
            {
                if (!_viewScratch.Contains(o.PlayerId)) diff++;
            }

            if (diff == 0) continue;

            Interlocked.Add(ref _obsMismatch, diff);

            p.Observers.Clear();
            foreach (var pid in _viewScratch)
            {
                if (_players.TryGetValue(pid, out var e)) p.Observers.Add(e);
            }
        }
    }

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// 上一窗口的平均帧内分段耗时。只给日志线程调用。
    /// <para>
    /// 帧超预算时先看这一行："combat 大"是怪物 AI/AOI，"down 大"才是下行编码/入队。
    /// </para>
    /// </summary>
    public string FrameProfile()
    {
        lock (_secLock)
        {
            long frames = Frame - _secPrevFrame;
            if (frames <= 0) return "n=0";

            double F(int i) => TicksToMs(_secTicks[i] - _secPrev[i]) / frames;

            double total = F(0), sweep = F(1), timers = F(2), move = F(3);
            double combat = F(4), bcast = F(5), down = F(6), pump = F(7), obs = F(8);
            double other = total - sweep - timers - move - combat - bcast - down - obs;

            // 只看本窗口内的不一致（累计值放在后面括号里），否则"曾经错过一次"会一直显示
            long checks = Interlocked.Read(ref _obsChecks);
            long mismatchTotal = Interlocked.Read(ref _obsMismatch);
            long mismatch = mismatchTotal - _prevObsMismatch;
            _prevObsMismatch = mismatchTotal;

            // 诊断"越跑越慢"：密度统计由场景线程每秒刷新到字段里。
            // 注意：这里绝对不能直接遍历 _players —— 本方法跑在日志线程上，
            // 遍历时玩家进出会抛 "Collection was modified"，会把日志任务直接打死。
            int moving = _statMoving;
            int obsAvg = _statObsAvg;
            int viewAvg = _statViewAvg;

            for (int i = 0; i < _secTicks.Length; i++) _secPrev[i] = _secTicks[i];
            _secPrevFrame = Frame;

            // 注意：Metrics 里的 frame avg 是"自启动以来累计平均"，会把当前超载值稀释；
            // 这里按窗口算 fps，才是此刻真实的调度频率（20Hz 目标）。
            long nowTicks = Stopwatch.GetTimestamp();
            double winSec = (nowTicks - _secPrevProfileTicks) / (double)Stopwatch.Frequency;
            _secPrevProfileTicks = nowTicks;
            double fps = winSec > 0 ? frames / winSec : 0;

            // 真算 vs 被抢占：进程 CPU / 帧 与 GC 暂停增量。
            // 若 cpu 明显小于 sum，说明时间片被别的进程抢走了（压测时 1800 个 Bot 也在本机跑）。
            double cpuMs = 0, gcMs = 0;
            try
            {
                SelfProcess.Refresh();
                double cpuNow = SelfProcess.TotalProcessorTime.TotalMilliseconds;
                cpuMs = frames > 0 ? (cpuNow - _secPrevCpuMs) / frames : 0;
                _secPrevCpuMs = cpuNow;
            }
            catch { }

            double gcNow = GC.GetTotalPauseDuration().TotalMilliseconds;
            gcMs = gcNow - _secPrevGcMs;
            _secPrevGcMs = gcNow;

            // 分配速率：这是判断"GC 是不是被自己喂爆"的直接证据
            long allocNow = GC.GetTotalAllocatedBytes(false);
            double allocMBs = winSec > 0 ? (allocNow - _prevAllocBytes) / 1048576.0 / winSec : 0;
            _prevAllocBytes = allocNow;

            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            int d0 = gc0 - _prevGc0, d1 = gc1 - _prevGc1, d2 = gc2 - _prevGc2;
            _prevGc0 = gc0;
            _prevGc1 = gc1;
            _prevGc2 = gc2;

            var memInfo = GC.GetGCMemoryInfo();
            long heapLimitMB = memInfo.TotalAvailableMemoryBytes >> 20;

            // 按线程拆分配来源
            long aScene = Interlocked.Read(ref Metrics.AllocSceneThread);
            long aFlush = Interlocked.Read(ref Metrics.AllocFlusherThread);
            long aSend = Interlocked.Read(ref Metrics.AllocSenderThread);
            double mbScene = winSec > 0 ? (aScene - _prevAllocScene) / 1048576.0 / winSec : 0;
            double mbFlush = winSec > 0 ? (aFlush - _prevAllocFlusher) / 1048576.0 / winSec : 0;
            double mbSend = winSec > 0 ? (aSend - _prevAllocSender) / 1048576.0 / winSec : 0;
            _prevAllocScene = aScene;
            _prevAllocFlusher = aFlush;
            _prevAllocSender = aSend;

            var sb = new StringBuilder(288);
            sb.Append($"n={frames} fps={fps:F1} sum={total + pump:F2}ms (pump={pump:F2} tick={total:F2}) | ");
            sb.Append($"cpu={cpuMs:F2}ms gc={gcMs:F0}ms alloc={allocMBs:F1}MB/s ");
            sb.Append($"(scene={mbScene:F1} flush={mbFlush:F1} send={mbSend:F1}) ");
            sb.Append($"gcN={d0}/{d1}/{d2} heapLimit={heapLimitMB}MB | ");
            sb.Append($"move={move:F2} combat={combat:F2} bcast={bcast:F2} down={down:F2} ");
            sb.Append($"timers={timers:F2} sweep={sweep:F2} obs={obs:F2} other={other:F2} ");
            sb.Append($"| obsCheck={checks} obsMismatch={mismatch} ");
            sb.Append($"players={_players.Count} moving={moving} obsAvg={obsAvg} viewAvg={viewAvg} ");
            sb.Append($"nodes={_grid.NodeCount} drops={_drops.Count} monsters={_monsterList.Count}");

            // LOD 效果：这一窗口一共跳过了多少次"中/远距离"的位置/状态更新
            long mid = Interlocked.Read(ref _lodMidSkipped);
            long far = Interlocked.Read(ref _lodFarSkipped);
            sb.Append($" lodSkip={mid - _prevLodMid}/{far - _prevLodFar}");
            sb.Append($" lodP={_lodPressure}");

            long culled = Interlocked.Read(ref _congCulled);
            sb.Append($" congCull={culled - _prevCongCulled}");
            _prevCongCulled = culled;

            sb.Append($" castRangeFail={Interlocked.Read(ref _castRangeFail)}");
            _prevLodMid = mid;
            _prevLodFar = far;

            return sb.ToString();
        }
    }

    private readonly TimerHeap _timers = new();
    private readonly List<PlayerEntity> _timeoutBuf = new();

    /// <summary>跨格时"新进入视野"的实体（复用缓冲，避免每个实体一条消息）。</summary>
    private readonly List<EntityView> _viewEnter = new();

    /// <summary>刷新玩家存活时间（任何来自该玩家的 RPC 都算）。</summary>
    private void TouchPlayer(long playerId)
    {
        if (playerId == 0) return;
        if (_players.TryGetValue(playerId, out var p))
            p.LastSeenMs = Environment.TickCount64;
    }

    /// <summary>每分钟扫描一次；超过 TTL 的玩家按幽灵移除，并清掉回推路由。</summary>
    private void SweepTimeouts()
    {
        if (_players.Count == 0) return;

        long now = Environment.TickCount64;
        _timeoutBuf.Clear();
        foreach (var p in _players.Values)
        {
            if (now - p.LastSeenMs > MmoConst.PlayerTimeoutMs)
                _timeoutBuf.Add(p);
        }

        for (int i = 0; i < _timeoutBuf.Count; i++)
        {
            var p = _timeoutBuf[i];
            Log.Warn($"[{Name}] player {p.PlayerId} timeout {now - p.LastSeenMs}ms，按幽灵移除");
            RemoveInternal(p, LeaveReason.Timeout, notify: true);
        }
    }

    private void HandleTimer(PlayerEntity p, in TimerEntry t)
    {
        switch (t.Kind)
        {
            case TimerKind.CastEnd:
                CompleteCast(p, (int)t.Payload, t.Handle);
                break;

            case TimerKind.Respawn:
                RespawnPlayer(p);
                break;
        }
    }

    private void StepMove(PlayerEntity p, long nowMs)
    {
        float dx = p.TargetX - p.X;
        float dz = p.TargetZ - p.Z;
        float distSq = dx * dx + dz * dz;
        float step = p.Speed * (_frameDeltaMs / 1000f);

        if (distSq <= step * step)
        {
            // S1：只有跨格才需要"移动前"的观察者集合。格内移动视野集合不变，
            // 旧实现每次都 Query9（3×3 格），是帧耗时最大的一项。
            if (WillCrossCell(p.Node, p.TargetX, p.TargetZ))
                FillObservers(p.Node, _obsBefore);

            bool crossed = _grid.Move(p.Node, p.TargetX, p.TargetZ);
            p.Moving = false;
            p.Dir = MathF.Atan2(dx, dz);

            if (crossed) OnCellChanged(p, _obsBefore);

            // 到达后给本人一次权威坐标校正
            _downlink.Send(p.PlayerId, Msg.ResSyncStatus, new ResSyncStatus
            {
                WorldId = p.WorldId,
                X = p.X,
                Z = p.Z,
                Dir = p.Dir,
                Status = (byte)CharacterStatus.Idle,
            });
            return;
        }

        float inv = 1f / MathF.Sqrt(distSq);
        float nx = p.X + dx * inv * step;
        float nz = p.Z + dz * inv * step;
        p.Dir = MathF.Atan2(dx, dz);

        var before2 = _obsBefore;
        if (WillCrossCell(p.Node, nx, nz)) FillObservers(p.Node, before2);
        bool crossed2 = _grid.Move(p.Node, nx, nz);
        if (crossed2) OnCellChanged(p, before2);
    }

    /// <summary>
    /// 这一步是否会跨 AOI 格。用于跳过不必要的 3×3 查询——
    /// 格内移动时视野集合与观察者集合都不变。
    /// </summary>
    private static bool WillCrossCell(AoiNode node, float nx, float nz)
        => AoiGrid.ToCell(nx) != node.CellX || AoiGrid.ToCell(nz) != node.CellZ;

    // ================================================================
    //  Phase 3：按距离分级更新（网络层 LOD）
    //
    //  密度扫描结论：成本 ∝ 移动人数 × 视野内实体数，20Hz 上限约"视野内 180~200 人"。
    //  但视野是 72×72 的方框，角落的实体在屏幕上只有几个像素，没必要 10Hz 跟新。
    //  近处 10Hz、中距 5Hz、远处 2Hz —— 等价于把高密度场景的"有效 V"砍半。
    //
    //  安全性：状态包发的是**绝对坐标**，跳过的帧不累积误差，下一包自愈。
    //  关键事件（伤害/死亡/施法）不受影响，它们有自己 20~30m 的裁剪半径。
    // ================================================================

    private const float LodNearSq = 24f * 24f;
    private const float LodMidSq = 48f * 48f;

    private enum LodTier : byte { Near = 0, Mid = 1, Far = 2 }

    private long _lodMidSkipped, _lodFarSkipped;
    private long _prevLodMid, _prevLodFar;

    /// <summary>因下行拥塞而按距离裁掉的状态更新次数（不计入 LOD 跳过）。</summary>
    private long _congCulled;
    private long _prevCongCulled;

    /// <summary>
    /// 自适应 LOD 压力档（由 <see cref="UpdateDensityStats"/> 每秒刷新）：
    /// 0 = 平均观察者 &lt;150（10/5/2Hz）；1 = ≥150（10/3.3/1.4Hz）；2 = ≥220（10/2.5/1Hz）。
    /// <para>同屏越挤，越把"中/远距离"的更新频率压下来——中远距离玩家在屏幕上只有几个像素。</para>
    /// </summary>
    private int _lodPressure;

    /// <summary>施法因"超出距离"被拒的次数（消息乱序的温度计）。</summary>
    private long _castRangeFail;

    private static LodTier TierOf(AoiNode viewer, AoiNode entity)
    {
        float dx = viewer.X - entity.X;
        float dz = viewer.Z - entity.Z;
        float d2 = dx * dx + dz * dz;

        if (d2 <= LodNearSq) return LodTier.Near;
        return d2 <= LodMidSq ? LodTier.Mid : LodTier.Far;
    }

    /// <summary>
    /// 这一帧要不要更新。<paramref name="seq"/> 必须是"广播序号"（每次广播 +1），
    /// **不能传 Frame**：位置广播只在偶数帧发生（`Frame % 2 == 0`），
    /// 用 Frame 做"每 2 帧一次"的取模会让 phase 为奇数的观察者永远不命中（玩家在别人屏幕上冻结）。
    /// <paramref name="phase"/> 打散相位，避免远处实体挤在同一帧发包。
    /// <para>周期随 <see cref="_lodPressure"/> 自适应，同屏越挤更新越稀疏。</para>
    /// </summary>
    private bool IsDue(LodTier tier, long seq, int phase)
    {
        if (tier == LodTier.Near) return true;

        int period = tier == LodTier.Mid
            ? (_lodPressure >= 2 ? 4 : _lodPressure == 1 ? 3 : 2)
            : (_lodPressure >= 2 ? 10 : _lodPressure == 1 ? 7 : 5);

        return (seq + phase) % period == 0;
    }

    private void OnCellChanged(PlayerEntity p, HashSet<long> beforeObservers)
    {
        Metrics.AoiCross();

        // ---------- A. 我的视野变化 ----------
        _grid.Query9(p.Node, _nodeBuf);
        _viewScratch.Clear();
        for (int i = 0; i < _nodeBuf.Count; i++)
        {
            var n = _nodeBuf[i];
            if (n.WorldId != p.WorldId) _viewScratch.Add(n.WorldId);
        }

        _idBuf.Clear();
        foreach (var wid in p.ViewSet)
            if (!_viewScratch.Contains(wid)) _idBuf.Add(wid);

        if (_idBuf.Count > 0)
        {
            _downlink.Send(p.PlayerId, Msg.ResLeaveAOI, new ResLeaveAOI { WorldIds = _idBuf.ToArray() });

            // 这些实体已离开我的视野：从我的 outbox 里删掉，避免字典随 worldId 增长
            for (int i = 0; i < _idBuf.Count; i++)
            {
                _buffer.ForgetState(p.PlayerId, _idBuf[i]);

                // 逆向索引：这些人我看不见了 → 从他们的观察者集合里去掉我
                if (FindPlayerByWorldId(_idBuf[i]) is PlayerEntity left)
                    left.Observers.Remove(p);
            }
        }

        // 新进入视野的实体：一次性合成一条 ResEnterAOI。
        // 【客户端契约】这是一份**增量追加列表**（不是"替换整个视野"）：
        //   - 进图首帧也是 ResEnterAOI，语义同样是"把这些实体加进来"；
        //   - 离开视野由 ResLeaveAOI（批量 worldId）通知。
        // 旧实现是每个实体一条 ResEntityEnter：一次跨格 ~30 个实体 = 30 次编码 + 30 次入队。
        _viewEnter.Clear();
        for (int i = 0; i < _nodeBuf.Count; i++)
        {
            var n = _nodeBuf[i];
            long wid = n.WorldId;
            if (wid == p.WorldId) continue;
            if (p.ViewSet.Contains(wid)) continue;

            _viewEnter.Add(BuildView(n));

            // 逆向索引：新看见的玩家，其观察者里加上我
            if (n.Entity is PlayerEntity seen) seen.Observers.Add(p);
        }

        if (_viewEnter.Count > 0)
            _downlink.Send(p.PlayerId, Msg.ResEnterAOI, new ResEnterAOI { Entities = _viewEnter.ToArray() });

        p.ViewSet.Clear();
        foreach (var wid in _viewScratch) p.ViewSet.Add(wid);

        // ---------- B. 别人看我的变化 ----------
        // 所有观察者收到的是同一条消息，用 Broadcast 只编码一次。
        FillObservers(p.Node, _obsAfter);

        _broadcastIds.Clear();

        foreach (var pid in beforeObservers)
        {
            if (_obsAfter.Contains(pid)) continue;
            _broadcastIds.Add(pid);
        }

        if (_broadcastIds.Count > 0)
        {
            for (int i = 0; i < _broadcastIds.Count; i++)
            {
                if (_players.TryGetValue(_broadcastIds[i], out var observer))
                {
                    observer.ViewSet.Remove(p.WorldId);
                    p.Observers.Remove(observer);       // 他看不见我了
                    _buffer.ForgetState(observer.PlayerId, p.WorldId);
                }
            }
            _downlink.Broadcast(_broadcastIds, Msg.ResEntityLeave, new ResEntityLeave { WorldId = p.WorldId });
        }

        _broadcastIds.Clear();
        foreach (var pid in _obsAfter)
        {
            if (beforeObservers.Contains(pid)) continue;
            _broadcastIds.Add(pid);
        }

        if (_broadcastIds.Count > 0)
        {
            var enterView = BuildView(p.Node);
            for (int i = 0; i < _broadcastIds.Count; i++)
            {
                if (_players.TryGetValue(_broadcastIds[i], out var observer))
                {
                    observer.ViewSet.Add(p.WorldId);
                    p.Observers.Add(observer);          // 他能看见我了
                }
            }
            _downlink.Broadcast(_broadcastIds, Msg.ResEntityEnter, new ResEntityEnter { Entity = enterView });
        }
    }

    private void BroadcastPositions()
    {
        // 广播序号：每广播一次 +1（用于 LOD 分频，不能用 Frame —— 见 IsDue 注释）
        long seq = Frame >> 1;

        foreach (var p in _players.Values)
        {
            if (!p.Moving) continue;

            // 自己：10Hz 校正（客户端预测后拿它纠偏）
            _downlink.Send(p.PlayerId, Msg.ResMoveTo, new ResMoveTo
            {
                WorldId = p.WorldId,
                X = p.X,
                Z = p.Z,
            });

            // 其他玩家：写进他们的 outbox，由 100ms 聚合包统一发。
            // 观察者集合是跨格时增量维护的（PlayerEntity.Observers），这里不再做 3×3 查询。
            // Phase 3：按距离分档，远处实体降频。Observers 存的是实体引用，直接读坐标。
            foreach (var viewer in p.Observers)
            {
                var tier = TierOf(viewer.Node, p.Node);

                // 拥塞时按距离裁剪：远距直接不发；level 2 连中距也不发。
                // 比"编码完整包再整包丢"更省，也让客户端近处仍然流畅。
                byte cong = _downlink.CongestionLevel(viewer.PlayerId);
                if (cong > 0 && tier == LodTier.Far) { _congCulled++; continue; }
                if (cong > 1 && tier == LodTier.Mid) { _congCulled++; continue; }

                if (!IsDue(tier, seq, (int)(viewer.PlayerId & 7)))
                {
                    if (tier == LodTier.Mid) _lodMidSkipped++;
                    else _lodFarSkipped++;
                    continue;
                }

                _buffer.StageMove(viewer.PlayerId, p.WorldId, p.X, p.Z, p.Dir);
            }
        }
    }

    // ---------------------------------------------------------------- 工具

    /// <summary>给某个玩家发"实体进入视野"，并同步他的 ViewSet。</summary>
    private void SendEntityEnter(long playerId, long worldId, EntityView view)
    {
        if (_players.TryGetValue(playerId, out var p)) p.ViewSet.Add(worldId);
        _downlink.Send(playerId, Msg.ResEntityEnter, new ResEntityEnter { Entity = view });
    }

    /// <summary>给某个玩家发"实体离开视野"，清 ViewSet + outbox。</summary>
    private void SendEntityLeave(long playerId, long worldId, ResEntityLeave msg = null)
    {
        if (_players.TryGetValue(playerId, out var p)) p.ViewSet.Remove(worldId);
        _downlink.Send(playerId, Msg.ResEntityLeave, msg ?? new ResEntityLeave { WorldId = worldId });
        _buffer.ForgetState(playerId, worldId);
    }

    /// <summary>实体死亡：它不再属于任何人的视野，但不发 ResEntityLeave。</summary>
    private void SendEntityDeath(long playerId, long worldId, ResDeath msg)
    {
        if (_players.TryGetValue(playerId, out var p)) p.ViewSet.Remove(worldId);
        _downlink.Send(playerId, Msg.ResDeath, msg);
        _buffer.ForgetState(playerId, worldId);
    }

    /// <summary>把能看到某个 node 的玩家写进复用集合（3×3 格，排除自己）。</summary>
    private void FillObservers(AoiNode node, HashSet<long> into)
    {
        into.Clear();
        _grid.Query9(node, _nodeBuf0);
        for (int i = 0; i < _nodeBuf0.Count; i++)
        {
            var n = _nodeBuf0[i];
            if (n.Kind != EntityKind.Player) continue;
            if (n.WorldId == node.WorldId) continue;
            into.Add(((PlayerEntity)n.Entity).PlayerId);
        }
    }

    private readonly List<AoiNode> _nodeBuf0 = new();
    private readonly HashSet<long> _obsBefore = new();
    private readonly HashSet<long> _obsAfter = new();
    private readonly HashSet<long> _viewScratch = new();

    /// <summary>按节点类型构建 AOI 视图。</summary>
    private EntityView BuildView(AoiNode n)
    {
        switch (n.Kind)
        {
            case EntityKind.Monster:
            {
                var m = (MonsterEntity)n.Entity;
                return new EntityView
                {
                    WorldId = m.WorldId,
                    PlayerId = 0,
                    Name = m.Name,
                    Kind = (byte)EntityKind.Monster,
                    X = m.X,
                    Z = m.Z,
                    Dir = m.Dir,
                    Hp = m.Hp,
                    MaxHp = m.MaxHp,
                    Level = m.Level,
                };
            }
            case EntityKind.Drop:
            {
                var d = (DropEntity)n.Entity;
                return new EntityView
                {
                    WorldId = d.WorldId,
                    Kind = (byte)EntityKind.Drop,
                    X = d.X,
                    Z = d.Z,
                    Tid = d.Tid,
                    Num = d.Num,
                    OwnerPlayerId = d.OwnerPlayerId,
                };
            }
            default:
            {
                var p = (PlayerEntity)n.Entity;
                return new EntityView
                {
                    WorldId = p.WorldId,
                    PlayerId = p.PlayerId,
                    Name = p.Name,
                    Kind = (byte)EntityKind.Player,
                    X = p.X,
                    Z = p.Z,
                    Dir = p.Dir,
                    Hp = p.Hp,
                    MaxHp = p.MaxHp,
                    Level = p.Level,
                };
            }
        }
    }

    public override void OnClosed()
    {
        _buffer.Clear();
        _grid.Clear();
        _players.Clear();
        _nodeIndex.Clear();
    }

    /// <summary>诊断用：当前在线玩家数。</summary>
    public int OnlinePlayers => _players.Count;
}
