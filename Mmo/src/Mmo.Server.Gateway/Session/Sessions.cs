using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Mmo.Core.Timing;
using Mmo.Shared.Common;

namespace Mmo.Server.Gateway.Sessions;

/// <summary>限流令牌桶：每秒补充 capacity 个令牌，桶容量等于每秒额度。</summary>
public sealed class TokenBucket
{
    private readonly int _capacity;
    private readonly int _refillPerSec;
    private double _tokens;
    private long _lastRefillMs;

    public TokenBucket(int capacity, int refillPerSec)
    {
        _capacity = Math.Max(1, capacity);
        _refillPerSec = Math.Max(1, refillPerSec);
        _tokens = _capacity;
        _lastRefillMs = FrameClock.NowMs;
    }

    public bool TryTake(int count = 1)
    {
        long now = FrameClock.NowMs;
        long elapsed = now - _lastRefillMs;
        if (elapsed > 0)
        {
            _lastRefillMs = now;
            _tokens = Math.Min(_capacity, _tokens + elapsed * _refillPerSec / 1000.0);
        }

        if (_tokens < count) return false;
        _tokens -= count;
        return true;
    }
}

/// <summary>
/// 会话邮箱 + 串行执行标志。
/// <para>
/// 同一会话的消息必须入队、由一个消费者按到达顺序逐条 await：
/// 鉴权 → 选角 → 进图这条链有隐含顺序依赖，并发执行会读到旧状态
/// （例如 SelectPlayer 还没写完状态，EnterScene 就返回 InvalidState）。
/// </para>
/// <para>
/// 空闲时没有消费者任务，所以不会多出"每会话一个长驻 Task"。
/// </para>
/// </summary>
public sealed class SessionMailbox
{
    private const int MaxMessages = 256;
    private const int MaxBytes = 512 * 1024;
    private readonly Queue<(uint msgId, Mmo.Shared.Protocol.IMessage msg, int bytes, long time)> _queue = new();
    private int _bytes;
    private int _draining;

    public int Count { get { lock (_queue) return _queue.Count; } }
    public bool IsEmpty => Count == 0;
    public int QueuedBytes { get { lock (_queue) return _bytes; } }
    public long OldestMs { get { lock (_queue) return _queue.TryPeek(out var item) ? Environment.TickCount64 - item.time : 0; } }

    public bool Post(uint msgId, Mmo.Shared.Protocol.IMessage msg, int bytes = 0)
    {
        lock (_queue)
        {
            if (bytes < 0 || bytes > MaxBytes - _bytes || _queue.Count >= MaxMessages) return false;
            _queue.Enqueue((msgId, msg, bytes, Environment.TickCount64));
            _bytes += bytes;
            return true;
        }
    }

    public bool TryDequeue(out uint msgId, out Mmo.Shared.Protocol.IMessage msg)
    {
        lock (_queue)
        {
            if (_queue.TryDequeue(out var item))
            {
                _bytes -= item.bytes;
                msgId = item.msgId;
                msg = item.msg;
                return true;
            }
        }

        msgId = 0;
        msg = null;
        return false;
    }

    /// <summary>抢占消费权。返回 true 表示由本次调用负责把队列排空。</summary>
    public bool TryBeginDrain() => System.Threading.Interlocked.CompareExchange(ref _draining, 1, 0) == 0;

    public void EndDrain() => System.Threading.Volatile.Write(ref _draining, 0);
}

/// <summary>网关会话。一条连接对应一个会话。</summary>
public sealed class Session
{
    private static long _nextId;

    public readonly long SessionId = System.Threading.Interlocked.Increment(ref _nextId);

    public long AccountId;
    public long PlayerId;
    public long SessionEpoch;
    internal int OfflineStarted;
    public long LastLeaseMs;
    public Net.TcpConnection Conn;

    /// <summary>角色名（选角成功后写入）。聊天路由要带上它——Chat 用这名字给消息打发送者快照。</summary>
    public string Name = "";

    /// <summary>角色等级（选角时写入；聊天里显示，过期由 Chat 向 Base 刷新）。</summary>
    public int Level = 1;

    /// <summary>资料查询限流：每玩家每秒 1 次，防止点名字刷爆 Base/Center。</summary>
    public readonly TokenBucket ProfileLimiter = new(2, 1);

    /// <summary>消息串行邮箱。</summary>
    public readonly SessionMailbox Mailbox = new();
    public readonly BusinessLane Business = new();

    public SessionState State = SessionState.Connected;

    /// <summary>-1 表示不在场景。</summary>
    public int SceneId = -1;
    public long WorldId;

    /// <summary>当前所在地图（进图成功后记录，用于识别"同图重复进图"）。</summary>
    public int MapId = -1;

    /// <summary>该玩家被分配到的场景进程地址（由 Line 服务裁决，进图时写入）。</summary>
    public string SceneHost;
    public int ScenePort;

    /// <summary>场景分片键：mapId&lt;&lt;32|lineId。之后所有场景指令都带它。</summary>
    public long SceneKey;

    /// <summary>当前所在线（同一张地图的第几条线）。</summary>
    public int LineId = -1;

    /// <summary>
    /// 正在进图。用于保证 **ResEnterScene 一定先于任何 SceneDownlink 推送**到达客户端，
    /// 同时作为"进图中重复进图"的闸门。
    /// </summary>
    public bool Entering;

    /// <summary>进图缓冲的互斥（Entering + EnterBuffer 一体）。</summary>
    public readonly object EnterGate = new();

    /// <summary>进图期间暂存的下行帧（按到达顺序），ResEnterScene 入队后再刷出。</summary>
    public readonly Queue<(uint msgId, byte[] frame)> EnterBuffer = new();

    public int EnterBufferBytes;
    public long EnterBufferDropped;

    /// <summary>进图缓冲硬上限：AOI 首帧高密度下约 40KB，留一倍余量。</summary>
    public const int EnterBufferLimit = 64 * 1024;

    public long LastRecvMs;

    /// <summary>上次统计时看到的丢弃帧数（背压判据）。</summary>
    public long LastDroppedFrames;

    /// <summary>上次给场景发存活心跳的时间（TickCount64）。</summary>
    public long LastSceneTouchMs;

    /// <summary>移动输入合并：只保留最新目标，每 50ms 由网关统一发一条 RPC。</summary>
    public readonly object MoveGate = new();
    public float PendingMoveX;
    public float PendingMoveZ;
    public bool MovePending;

    /// <summary>已经往会话邮箱投递过一次"刷移动"内部消息，避免 50ms 循环重复投递堆积。</summary>
    public bool MoveFlushPosted;

    /// <summary>当前拥塞等级：0 正常，1 半速，2 四分之一速。只在变化时通知场景。</summary>
    public byte CongestionLevel;

    /// <summary>连续多少个 2s 窗口没有丢帧（用于降级恢复）。</summary>
    public int CleanWindows;

    public readonly TokenBucket Limiter =
        new(MmoConst.PacketsPerSecond, MmoConst.PacketsPerSecond);

    // 限流错误回包也必须有界，防止过量请求变成无限制发送。
    public readonly TokenBucket RejectionLimiter = new(MmoConst.PacketsPerSecond, MmoConst.PacketsPerSecond);

    public Session(Net.TcpConnection conn)
    {
        Conn = conn;
        LastRecvMs = FrameClock.NowMs;
    }
}

/// <summary>
/// 会话表。三个索引：按连接、按账号、按角色。
/// 所有操作都在网关的 IO 线程/定时线程里，使用 ConcurrentDictionary 保险。
/// </summary>
public sealed class SessionManager
{
    private readonly ConcurrentDictionary<long, Session> _byConn = new();
    private readonly ConcurrentDictionary<long, Session> _byAccount = new();
    private readonly ConcurrentDictionary<long, Session> _byPlayer = new();

    public int Count => _byConn.Count;

    public Session OnConnected(Net.TcpConnection conn)
    {
        var s = new Session(conn);
        _byConn[conn.Id] = s;
        return s;
    }

    public Session GetByConn(long connId)
        => _byConn.TryGetValue(connId, out var s) ? s : null;

    public Session GetByPlayer(long playerId)
        => _byPlayer.TryGetValue(playerId, out var s) ? s : null;

    /// <summary>鉴权通过：绑定账号。若同账号已有会话则返回旧会话（用于顶号）。</summary>
    public Session BindAccount(Session session, long accountId)
    {
        session.AccountId = accountId;
        session.State = SessionState.Authed;

        Session old = null;
        _byAccount.AddOrUpdate(accountId, session, (_, existing) =>
        {
            old = existing;
            return session;
        });
        return old == session ? null : old;
    }

    /// <summary>选角完成：绑定角色。</summary>
    public Session BindPlayer(Session session, long playerId, long epoch)
    {
        session.SessionEpoch = epoch;
        session.LastLeaseMs = Environment.TickCount64;
        session.PlayerId = playerId;
        session.State = SessionState.InBase;
        while (true)
        {
            if (_byPlayer.TryGetValue(playerId, out var old))
            {
                if (old == session) return null;
                if (old.SessionEpoch >= epoch) return session;
                if (_byPlayer.TryUpdate(playerId, session, old)) return old;
            }
            else if (_byPlayer.TryAdd(playerId, session)) return null;
        }
    }

    public void MarkInScene(Session session, int sceneId, long worldId)
    {
        session.State = SessionState.InScene;
        session.SceneId = sceneId;
        session.WorldId = worldId;
    }


    public void Remove(Session session)
    {
        if (session == null) return;

        _byConn.TryRemove(session.Conn.Id, out _);

        // **条件删除**：顶号时映射已经指向新会话，直接 TryRemove(key) 会把新会话也删掉。
        // 这里只在"当前值确实是这个会话"时才移除。
        if (session.AccountId != 0)
            ((ICollection<KeyValuePair<long, Session>>)_byAccount)
                .Remove(new KeyValuePair<long, Session>(session.AccountId, session));

        if (session.PlayerId != 0)
            ((ICollection<KeyValuePair<long, Session>>)_byPlayer)
                .Remove(new KeyValuePair<long, Session>(session.PlayerId, session));

        session.State = SessionState.Connected;
        session.SceneId = -1;
    }

    /// <summary>扫描超时会话。</summary>
    public List<Session> CollectTimedOut(long nowMs, int timeoutMs)
    {
        var list = new List<Session>();
        foreach (var kv in _byConn)
        {
            var s = kv.Value;
            if (nowMs - s.LastRecvMs > timeoutMs) list.Add(s);
        }
        return list;
    }

    public IEnumerable<Session> All => _byConn.Values;
}
