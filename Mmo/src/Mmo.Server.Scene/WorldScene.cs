using System;
using System.Collections.Generic;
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
}

public sealed class EnterPayload
{
    public SpatialSnapshot Snapshot;
    public TaskCompletionSource<EnterSceneResult> Tcs;
}

public sealed class MovePayload
{
    public float X;
    public float Z;
}

/// <summary>
/// 世界场景（Cell 侧）。持有空间态，单线程运行。
/// <para>
/// 所有状态只在 Tick/Handle 里改，外部只能 Post。这是整个架构的地基。
/// </para>
/// </summary>
public sealed class WorldScene : SceneActor
{
    private readonly AoiGrid _grid = new();
    private readonly Dictionary<long, PlayerEntity> _players = new();
    private readonly List<AoiNode> _nodeBuf = new();
    private readonly List<long> _observerBuf = new();
    private readonly List<long> _idBuf = new();
    private readonly List<TimerEntry> _dueBuf = new();

    private readonly IClientDownlink _downlink;
    private readonly int _mapId;
    private long _nextWorldId;

    private long _lastBroadcastFrame = -1;

    /// <summary>玩家离开场景时回调（用于把位置写回 Base）。</summary>
    public Action<long, int, float, float> OnPlayerLeft;

    public int MapId => _mapId;
    public int PlayerCount => _players.Count;

    public WorldScene(int sceneId, int mapId, IClientDownlink downlink) : this(sceneId, mapId, downlink, 1)
    {
    }

    public WorldScene(int sceneId, int mapId, IClientDownlink downlink, int lineIndex)
    {
        Id = sceneId;
        Name = $"map{mapId}-line{lineIndex}";
        _mapId = mapId;
        _downlink = downlink;
        _nextWorldId = sceneId * 1_000_000 + 1;
    }

    // ---------------------------------------------------------------- 邮箱

    protected override void Handle(in SceneMessage msg)
    {
        switch (msg.Kind)
        {
            case SceneMsgKind.PlayerEnter:
            {
                var payload = (EnterPayload)msg.Payload;
                HandleEnter(payload);
                break;
            }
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
        }
    }

    // ---------------------------------------------------------------- 进入

    private void HandleEnter(EnterPayload payload)
    {
        var snap = payload.Snapshot;

        if (_players.TryGetValue(snap.PlayerId, out var existing))
        {
            // 重复进场景：先移除旧的，避免出现两个实体
            RemoveInternal(existing, LeaveReason.Transfer, notify: true);
        }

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
            AccountId = snap.AccountId,
            WorldId = node.WorldId,
            Name = snap.Name,
            Level = snap.Level,
            Node = node,
            Hp = snap.Hp,
            MaxHp = snap.MaxHp,
            Mp = snap.Mp,
            MaxMp = snap.MaxMp,
            TargetX = snap.X,
            TargetZ = snap.Z,
            Moving = false,
            Speed = MmoConst.PlayerSpeed,
            Combat = CombatState.Idle,
        };
        node.Entity = p;

        _players[p.PlayerId] = p;
        _grid.Insert(node);

        // 1) 给新玩家：视野内所有实体的全量快照
        var view = new List<EntityView>();
        _grid.Query9(node, _nodeBuf);
        foreach (var n in _nodeBuf)
        {
            if (n.Kind != EntityKind.Player) continue;
            var other = (PlayerEntity)n.Entity;
            view.Add(BuildView(other));
            p.ViewSet.Add(other.WorldId);
        }

        _downlink.Send(p.PlayerId, Msg.ResEnterAOI, new ResEnterAOI { Entities = view.ToArray() });

        // 2) 给视野内的其他人：新实体进来了
        var enterView = BuildView(p);
        GetObservers(p, _observerBuf);
        for (int i = 0; i < _observerBuf.Count; i++)
            _downlink.Send(_observerBuf[i], Msg.ResEntityEnter, new ResEntityEnter { Entity = enterView });

        Log.Info($"[{Name}] enter player={p.PlayerId} world={p.WorldId} pos=({p.X:F1},{p.Z:F1}) observers={_observerBuf.Count} selfView={view.Count} total={_players.Count}");

        payload.Tcs?.TrySetResult(new EnterSceneResult
        {
            Code = ErrorCode.Ok,
            WorldId = p.WorldId,
            SceneId = Id,
            X = p.X,
            Z = p.Z,
        });
    }

    // ---------------------------------------------------------------- 移动

    private void HandleMove(long playerId, float x, float z)
    {
        if (!_players.TryGetValue(playerId, out var p)) return;

        if (!CombatRules.CanMove(p.Combat))
        {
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

    private void RemoveInternal(PlayerEntity p, LeaveReason reason, bool notify)
    {
        if (notify)
        {
            GetObservers(p, _observerBuf);
            var leave = new ResEntityLeave { WorldId = p.WorldId };
            for (int i = 0; i < _observerBuf.Count; i++)
                _downlink.Send(_observerBuf[i], Msg.ResEntityLeave, leave);
        }

        _grid.Remove(p.Node);
        _players.Remove(p.PlayerId);
        p.ViewSet.Clear();

        OnPlayerLeft?.Invoke(p.PlayerId, _mapId, p.X, p.Z);

        Log.Info($"[{Name}] leave player={p.PlayerId} reason={reason} total={_players.Count}");
    }

    // ---------------------------------------------------------------- Tick

    public override void Tick(long nowMs)
    {
        Frame++;

        // 1) 定时器（M1 还没用上，但链路要通）
        _timers.Collect(Frame, _dueBuf);
        for (int i = 0; i < _dueBuf.Count; i++)
        {
            var t = _dueBuf[i];
            if (_players.TryGetValue(t.OwnerId, out var owner) && owner.Generation == t.Generation)
                HandleTimer(owner, t);
        }

        // 2) 推进移动
        bool anyMoved = false;
        foreach (var p in _players.Values)
        {
            if (!p.Moving) continue;
            StepMove(p, nowMs);
            if (p.Moving) anyMoved = true;
        }

        // 3) 位置广播（10Hz，即每 2 个逻辑帧）
        if (anyMoved && Frame % MmoConst.BroadcastEveryNTick == 0)
            BroadcastPositions();
    }

    private readonly TimerHeap _timers = new();

    private void HandleTimer(PlayerEntity p, in TimerEntry t)
    {
        switch (t.Kind)
        {
            case TimerKind.MoveStop:
                p.Moving = false;
                break;
        }
    }

    private float _frameDeltaMs = 1000f / MmoConst.TickRate;

    private void StepMove(PlayerEntity p, long nowMs)
    {
        float dx = p.TargetX - p.X;
        float dz = p.TargetZ - p.Z;
        float distSq = dx * dx + dz * dz;
        float step = p.Speed * (_frameDeltaMs / 1000f);

        if (distSq <= step * step)
        {
            int oldCx = p.Node.CellX, oldCz = p.Node.CellZ;
            var before = SnapshotObservers(p);

            bool crossed = _grid.Move(p.Node, p.TargetX, p.TargetZ);
            p.Moving = false;
            p.Dir = MathF.Atan2(dx, dz);

            if (crossed) OnCellChanged(p, before);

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

        float nx = p.X + dx / MathF.Sqrt(distSq) * step;
        float nz = p.Z + dz / MathF.Sqrt(distSq) * step;
        p.Dir = MathF.Atan2(dx, dz);

        int oldCx2 = p.Node.CellX, oldCz2 = p.Node.CellZ;
        var before2 = SnapshotObservers(p);

        bool crossed2 = _grid.Move(p.Node, nx, nz);
        if (crossed2) OnCellChanged(p, before2);
    }

    /// <summary>记录移动前的观察者集合，用于跨格后做双向差分。</summary>
    private HashSet<long> SnapshotObservers(PlayerEntity p)
    {
        var set = new HashSet<long>();
        GetObservers(p, _observerBuf);
        for (int i = 0; i < _observerBuf.Count; i++) set.Add(_observerBuf[i]);
        return set;
    }

    private void OnCellChanged(PlayerEntity p, HashSet<long> beforeObservers)
    {
        Metrics.AoiCross();

        // ---------- A. 我的视野变化 ----------
        var newViewIds = new List<long>();
        _grid.Query9(p.Node, _nodeBuf);
        foreach (var n in _nodeBuf)
            if (n.Kind == EntityKind.Player) newViewIds.Add(n.WorldId);

        var newViewSet = new HashSet<long>(newViewIds);

        // 离开视野的
        _idBuf.Clear();
        foreach (var wid in p.ViewSet)
            if (!newViewSet.Contains(wid)) _idBuf.Add(wid);

        if (_idBuf.Count > 0)
        {
            var leave = new ResLeaveAOI { WorldIds = _idBuf.ToArray() };
            _downlink.Send(p.PlayerId, Msg.ResLeaveAOI, leave);
        }

        // 进入视野的
        for (int i = 0; i < newViewIds.Count; i++)
        {
            long wid = newViewIds[i];
            if (p.ViewSet.Contains(wid)) continue;

            var node = FindNode(wid);
            if (node == null) continue;

            _downlink.Send(p.PlayerId, Msg.ResEntityEnter, new ResEntityEnter
            {
                Entity = BuildView((PlayerEntity)node.Entity),
            });
        }

        p.ViewSet.Clear();
        foreach (var wid in newViewIds) p.ViewSet.Add(wid);

        // ---------- B. 别人看我的变化 ----------
        var afterObservers = SnapshotObservers(p);

        // 之前能看到我、现在看不到 → 发 leave
        var leaveView = new ResEntityLeave { WorldId = p.WorldId };
        foreach (var pid in beforeObservers)
            if (!afterObservers.Contains(pid))
                _downlink.Send(pid, Msg.ResEntityLeave, leaveView);

        // 之前看不到、现在能看到 → 发 enter
        var enterView = BuildView(p);
        foreach (var pid in afterObservers)
            if (!beforeObservers.Contains(pid))
                _downlink.Send(pid, Msg.ResEntityEnter, new ResEntityEnter { Entity = enterView });
    }

    private AoiNode FindNode(long worldId)
    {
        // 视野很小（通常 < 50），线性找足够
        foreach (var n in _nodeBuf)
            if (n.WorldId == worldId) return n;
        return null;
    }

    private void BroadcastPositions()
    {
        foreach (var p in _players.Values)
        {
            if (!p.Moving) continue;

            GetObservers(p, _observerBuf);
            if (_observerBuf.Count == 0) continue;

            _downlink.Broadcast(_observerBuf, Msg.ResMoveTo, new ResMoveTo
            {
                WorldId = p.WorldId,
                X = p.X,
                Z = p.Z,
            });
        }
    }

    // ---------------------------------------------------------------- 工具

    /// <summary>能看到 p 的其他玩家（3×3 格内，不含自己）。</summary>
    private void GetObservers(PlayerEntity p, List<long> result)
    {
        result.Clear();
        _grid.Query9(p.Node, _nodeBuf0);
        for (int i = 0; i < _nodeBuf0.Count; i++)
        {
            var n = _nodeBuf0[i];
            if (n.Kind != EntityKind.Player) continue;
            result.Add(((PlayerEntity)n.Entity).PlayerId);
        }
    }

    private readonly List<AoiNode> _nodeBuf0 = new();

    private static EntityView BuildView(PlayerEntity p) => new()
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

    public override void OnClosed()
    {
        _grid.Clear();
        _players.Clear();
    }

    /// <summary>诊断用：当前在线玩家数。</summary>
    public int OnlinePlayers => _players.Count;
}
