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

/// <summary>网关会话。M1 只挂一条连接。</summary>
public sealed class Session
{
    private static long _nextId;

    public readonly long SessionId = System.Threading.Interlocked.Increment(ref _nextId);

    public long AccountId;
    public long PlayerId;
    public Net.TcpConnection Conn;

    public SessionState State = SessionState.Connected;

    /// <summary>-1 表示不在场景。</summary>
    public int SceneId = -1;
    public long WorldId;

    public long LastRecvMs;
    public readonly TokenBucket Limiter =
        new(MmoConst.PacketsPerSecond, MmoConst.PacketsPerSecond);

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
    public Session BindPlayer(Session session, long playerId)
    {
        session.PlayerId = playerId;
        session.State = SessionState.InBase;

        Session old = null;
        _byPlayer.AddOrUpdate(playerId, session, (_, existing) =>
        {
            old = existing;
            return session;
        });
        return old == session ? null : old;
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
        if (session.AccountId != 0) _byAccount.TryRemove(session.AccountId, out _);
        if (session.PlayerId != 0) _byPlayer.TryRemove(session.PlayerId, out _);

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
