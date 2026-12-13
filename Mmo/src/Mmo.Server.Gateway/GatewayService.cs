using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Core.Timing;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Redis;
using Mmo.Server.Gateway.Net;
using Mmo.Server.Gateway.Rpc;
using Mmo.Server.Gateway.Sessions;

namespace Mmo.Server.Gateway;

/// <summary>
/// 网关：连接 + 拆包 + 鉴权 + 路由 + 下行编码。
/// <para>
/// 明确不做：不查库、不算战斗、不做业务校验。
/// 上行只做"反序列化 + 分发"，下行只做"编码一次 + 多人复用"。
/// </para>
/// </summary>
public sealed partial class GatewayService : IClientDownlink
{
    private readonly MessageRegistry _registry;
    private readonly ProtobufNetCodec _codec;
    private readonly SessionManager _sessions = new();
    private readonly TcpServer _server;
    private readonly IAuthService _auth;
    private readonly IBaseService _base;
    private readonly SceneRouter _scenes;

    [ThreadStatic] private static byte[] _scratch;

    private long _moveIn;
    private long _moveOut;

    private CancellationTokenSource _cts;

    public SessionManager Sessions => _sessions;
    public int Port => _server.Port;

    /// <summary>收到的移动输入数（合并前）。</summary>
    public long MoveIn => Interlocked.Read(ref _moveIn);

    /// <summary>实际转给场景的 MoveTo RPC 数（合并后）。</summary>
    public long MoveOut => Interlocked.Read(ref _moveOut);


    public GatewayService(int port, IAuthService auth, IBaseService baseSvc, SceneRouter scenes)
    {
        _registry = MessageRegistry.CreateDefault();
        _codec = new ProtobufNetCodec(_registry);
        _auth = auth;
        _base = baseSvc;
        _scenes = scenes;

        _server = new TcpServer(port);
        _server.OnAccepted = OnAccepted;
    }

    private StackExchange.Redis.ChannelMessageQueue _replacements;

    public async Task StartAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // 聊天频道事件的广播 worker（编码一次 + 本地过滤下发）
        _replacements = await PlayerSessions.Live.WatchAsync((pid, epoch) =>
        {
            var s = _sessions.GetByPlayer(pid);
            if (s?.SessionEpoch == epoch) Revoke(s);
        }).ConfigureAwait(false);
        StartChatFanout();
        _ = StopPushLoopAsync();

        _ = Task.Run(() => SweeperLoopAsync(_cts.Token));
        await _server.RunAsync(_cts.Token).ConfigureAwait(false);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _stops.Writer.TryComplete();
        _replacements?.Unsubscribe();
        _server.Stop();
    }

    // ---------------------------------------------------------------- 连接

    private void OnAccepted(TcpConnection conn)
    {
        var session = _sessions.OnConnected(conn);
        conn.OnFrame = OnFrame;
        if (_cts != null) conn.OnClosed = Closed;
        Log.Info($"[gateway] +conn {conn.Id} from {conn.RemoteAddress} (total={_sessions.Count})");
    }

    // ---------------------------------------------------------------- 上行

    private sealed class LimitedRequest : IMessage
    {
        public static readonly LimitedRequest Instance = new();
    }

    private void OnFrame(TcpConnection conn, in FrameHeader header, ReadOnlySpan<byte> payload)
    {
        var session = _sessions.GetByConn(conn.Id);
        if (session == null || conn.IsClosed) return;

        session.LastRecvMs = FrameClock.NowMs;

        if (!session.Limiter.TryTake())
        {
            Metrics.RateLimit();
            if (session.State < SessionState.InBase ||
                (!GatewayGlobalMap.ContainsKey(header.MsgId) && header.MsgId != Msg.ReqCast && header.MsgId != Msg.ReqPickup))
                return;
            if (!session.RejectionLimiter.TryTake() ||
                !session.Mailbox.Post(header.MsgId, LimitedRequest.Instance, (int)header.Length))
            {
                session.Conn.Close();
                return;
            }
            TryDrain(session);
            return;
        }

        IMessage msg;
        try
        {
            msg = _codec.Decode(in header, payload);
        }
        catch (Exception ex)
        {
            Metrics.DecodeErr();
            Log.Warn($"[gateway] decode 0x{header.MsgId:X8} failed: {ex.Message}");
            return;
        }

        if (msg == null)
        {
            Metrics.DecodeErr();
            Log.Warn($"[gateway] unknown msg 0x{header.MsgId:X8}");
            return;
        }

        // 投递到会话邮箱，由串行消费者按"到达顺序"处理。
        // 这里不 await：读循环必须立刻回去读下一个包，否则同一条连接会被串行化。
        if (!session.Mailbox.Post(header.MsgId, msg, (int)header.Length))
        {
            Metrics.RateLimit();
            session.Conn.Close();
            return;
        }
        TryDrain(session);
    }

    private async Task DispatchAsync(Session session, uint msgId, IMessage msg)
    {
        if (session.Conn.IsClosed) return;
        switch (msgId)
        {
            case var _ when msgId == Msg.ReqHeartbeat:
                Send(session, Msg.ResHeartbeat, new ResHeartbeat { ServerTimeMs = FrameClock.NowMs });
                return;

            case var _ when msgId == Msg.ReqAuth:
                HandleAuth(session, (ReqAuth)msg);
                return;

            case var _ when msgId == Msg.ReqPlayerList:
                await HandlePlayerListAsync(session).ConfigureAwait(false);
                return;

            case var _ when msgId == Msg.ReqSelectPlayer:
                await HandleSelectPlayerAsync(session, (ReqSelectPlayer)msg).ConfigureAwait(false);
                return;

            case var _ when msgId == Msg.ReqPlayerProfile:
                await HandlePlayerProfileAsync(session, (ReqPlayerProfile)msg).ConfigureAwait(false);
                return;

            case var _ when msgId == Msg.ReqEnterScene:
                await HandleEnterSceneAsync(session, (ReqEnterScene)msg).ConfigureAwait(false);
                return;

            case var _ when msgId == Msg.ReqMoveTo:
                HandleMoveTo(session, (ReqMoveTo)msg);
                return;

            // 内部消息：把该会话待发的移动刷出去。走会话邮箱是为了让"刷移动"和后续命令
            // 由**同一个消费者**按顺序执行 —— 直接由定时器发 RPC 会绕过顺序。
            case InternalFlushMove:
                await FlushPendingMoveAsync(session).ConfigureAwait(false);
                return;

            // ---- 全局服务（统一转发到 RPC）----
            case var _ when GatewayGlobalMap.ContainsKey(msgId):
                await HandleGlobalAsync(session, msgId, msg).ConfigureAwait(false);
                return;

            // ---- 战斗 ----
            // 这三个都改成了 await：保证"先刷出待发移动，再发这条命令"，且命令本身
            // 在会话邮箱里是**单写者**发出的（不再 Task.Run 并发抢锁 → 顺序由调度决定）。
            case var _ when msgId == Msg.ReqCast:
                await HandleCastAsync(session, (ReqCast)msg).ConfigureAwait(false);
                return;

            case var _ when msgId == Msg.ReqAttack:
                await HandleAttackAsync(session, (ReqAttack)msg).ConfigureAwait(false);
                return;

            case var _ when msgId == Msg.ReqPickup:
                await HandlePickupAsync(session, (ReqPickup)msg).ConfigureAwait(false);
                return;

            default:
                Log.Debug($"[gateway] unhandled msg 0x{msgId:X8}");
                return;
        }
    }

    // ---------------------------------------------------------------- 串行消费

    /// <summary>尝试启动该会话的串行消费。</summary>
    private void TryDrain(Session session)
    {
        if (!session.Mailbox.TryBeginDrain()) return;   // 已有消费者在跑
        _ = DrainAsync(session);
    }

    /// <summary>
    /// 按到达顺序逐条处理该会话的消息。
    /// <para>
    /// 一条会话最多一个消费者，**顺序由到达顺序保证**——
    /// 鉴权 → 选角 → 进图这条链有隐含顺序依赖，乱序会直接失败。
    /// </para>
    /// </summary>
    private async Task DrainAsync(Session session)
    {
        try
        {
            while (session.Mailbox.TryDequeue(out uint msgId, out IMessage msg))
            {
                try
                {
                    if (msg is LimitedRequest)
                    {
                        long limitedEpoch = session.SessionEpoch;
                        if (!BusinessLane.IsRealtime(msgId)) await session.Business.Barrier.ConfigureAwait(false);
                        if (session.Conn.IsClosed || limitedEpoch != session.SessionEpoch ||
                            _sessions.GetByPlayer(session.PlayerId) != session) continue;
                        if (msgId == Msg.ReqCast) Send(session, Msg.ResCast, new ResCast { Code = ErrorCode.RateLimited });
                        else if (msgId == Msg.ReqPickup) Send(session, Msg.ResPickup, new ResPickup { Code = ErrorCode.RateLimited });
                        else SendError(session, msgId, ErrorCode.RateLimited);
                        continue;
                    }
                    if (session.State == SessionState.InScene && GatewayGlobalMap.ContainsKey(msgId))
                    {
                        // 复制循环变量，避免排队任务读取到下一帧的请求或接管后的身份。
                        uint id = msgId;
                        var request = msg;
                        long epoch = session.SessionEpoch;
                        long deadline = Environment.TickCount64 + 3000;
                        if (!session.Business.TryPost(async () =>
                        {
                            if (session.Conn.IsClosed || epoch != session.SessionEpoch ||
                                _sessions.GetByPlayer(session.PlayerId) != session) return;
                            int remaining = (int)(deadline - Environment.TickCount64);
                            if (remaining <= 0) SendError(session, id, ErrorCode.Timeout);
                            else await HandleGlobalAsync(session, id, request, remaining).ConfigureAwait(false);
                        }))
                        {
                            Metrics.RateLimit();
                            // 客户端按消息号等待响应，拒绝也不能越过此前已受理的同类请求。
                            await session.Business.Barrier.ConfigureAwait(false);
                            if (!session.Conn.IsClosed && session.SessionEpoch == epoch &&
                                _sessions.GetByPlayer(session.PlayerId) == session)
                                SendError(session, id, ErrorCode.RateLimited);
                        }
                        continue;
                    }
                    if (msgId != InternalFlushMove && !BusinessLane.IsRealtime(msgId))
                        await session.Business.Barrier.ConfigureAwait(false);
                    await DispatchAsync(session, msgId, msg).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error($"[gateway] dispatch 0x{msgId:X8} failed", ex);
                }
            }
        }
        finally
        {
            session.Mailbox.EndDrain();

            // 清标志的瞬间可能又有新消息进来，这里补一次检查，避免消息卡在队列里
            if (!session.Mailbox.IsEmpty) TryDrain(session);
            else if (session.Conn.IsClosed) FinishClosed(session);
        }
    }

    // ---------------------------------------------------------------- 业务

    private void HandleAuth(Session session, ReqAuth req)
    {
        if (session.State != SessionState.Connected)
        {
            Send(session, Msg.ResAuth, new ResAuth { Code = ErrorCode.InvalidState, Message = "already authed" });
            return;
        }

        AuthResult result;
        try
        {
            result = _auth.Authenticate(req.Token);
        }
        catch (Exception ex)
        {
            Log.Error("[gateway] auth threw", ex);
            result = new AuthResult { Code = ErrorCode.SystemErr, Message = "auth error" };
        }

        if (!result.Ok)
        {
            Metrics.AuthFail++;
            Send(session, Msg.ResAuth, new ResAuth { Code = result.Code, Message = result.Message });
            Log.Warn($"[gateway] auth failed: {result.Message}");
            return;
        }

        Metrics.AuthOk++;

        // 顶号：同账号已有会话 → 通知并踢掉
        var old = _sessions.BindAccount(session, result.AccountId);
        if (old != null && old != session)
        {
            Metrics.Kicked++;
            Send(old, Msg.NotifyKick, new NotifyKick { Reason = ErrorCode.AlreadyOnline, Message = "账号在别处登录" });
            _sessions.Remove(old);
            old.Conn.Close();
            Log.Info($"[gateway] kick old session of account {result.AccountId}");
        }

        Send(session, Msg.ResAuth, new ResAuth
        {
            Code = ErrorCode.Ok,
            AccountId = result.AccountId,
        });

        Log.Info($"[gateway] auth ok account={result.AccountId} conn={session.Conn.Id}");
    }

    private async Task HandlePlayerListAsync(Session session)
    {
        if (session.State < SessionState.Authed)
        {
            Send(session, Msg.ResPlayerList, new ResPlayerList { Code = ErrorCode.NotAuthed, Players = Array.Empty<PlayerBrief>() });
            return;
        }

        try
        {
            var r = await _base.GetPlayerListAsync(session.AccountId).ConfigureAwait(false);
            Send(session, Msg.ResPlayerList, new ResPlayerList
            {
                Code = r.Code,
                Players = r.Players ?? Array.Empty<PlayerBrief>(),
            });
        }
        catch (Exception ex)
        {
            Log.Error("[gateway] player list failed", ex);
            Send(session, Msg.ResPlayerList, new ResPlayerList { Code = ErrorCode.SystemErr, Players = Array.Empty<PlayerBrief>() });
        }
    }

    private async Task HandleSelectPlayerAsync(Session session, ReqSelectPlayer req)
    {
        if (session.State < SessionState.Authed)
        {
            Send(session, Msg.ResSelectPlayer, new ResSelectPlayer { Code = ErrorCode.NotAuthed });
            return;
        }

        try
        {
            if (session.State != SessionState.Authed)
            {
                Send(session, Msg.ResSelectPlayer, new ResSelectPlayer { Code = ErrorCode.InvalidState });
                return;
            }
            var r = await _base.SelectPlayerAsync(req.PlayerId, session.AccountId).ConfigureAwait(false);
            if (r.Code != ErrorCode.Ok)
            {
                Send(session, Msg.ResSelectPlayer, new ResSelectPlayer { Code = r.Code });
                return;
            }

            if (session.Conn.IsClosed || r.SessionEpoch <= 0 ||
                !await PlayerSessions.Live.IsCurrentAsync(req.PlayerId, r.SessionEpoch).ConfigureAwait(false))
            {
                Revoke(session);
                return;
            }
            var old = _sessions.BindPlayer(session, req.PlayerId, r.SessionEpoch);
            if (old == session || session.Conn.IsClosed)
            {
                Revoke(session);
                return;
            }
            if (old != null && old != session)
            {
                Metrics.Kicked++;
                Send(old, Msg.NotifyKick, new NotifyKick { Reason = ErrorCode.AlreadyOnline, Message = "角色在别处登录" });
                _sessions.Remove(old);
                old.Conn.Close();
            }

            // 聊天展示要"名字 + 等级"，选角响应里正好有：存到会话上，随 ChatRoute 上报。
            session.Name = r.Player?.Name ?? "";
            session.Level = r.Player?.Level ?? 1;

            Send(session, Msg.ResSelectPlayer, new ResSelectPlayer
            {
                Code = ErrorCode.Ok,
                Player = r.Player,
                Hp = r.Hp,
                MaxHp = r.MaxHp,
                Mp = r.Mp,
                MaxMp = r.MaxMp,
            });

            // 登记聊天路由：选角后就能聊（不需要先进场景），进图成功会再报一次补 SceneKey。
            await SendChatRouteAsync(session).ConfigureAwait(false);

            // 好友列表的在线状态
            NotifyCenterOnline(session, true);
        }
        catch (Exception ex)
        {
            Log.Error("[gateway] select player failed", ex);
            Send(session, Msg.ResSelectPlayer, new ResSelectPlayer { Code = ErrorCode.SystemErr });
        }
    }

    private async Task HandleEnterSceneAsync(Session session, ReqEnterScene req)
    {
        if (session.State < SessionState.InBase)
        {
            Send(session, Msg.ResEnterScene, new ResEnterScene { Code = ErrorCode.InvalidState });
            return;
        }

        // ① 进图中重复请求：直接拒绝。
        //    否则两次 EnterScene 并发，场景侧会"删了又建"，WorldId 抖动 + 观察者看到闪现。
        lock (session.EnterGate)
        {
            if (session.Entering)
            {
                Log.Warn($"[gateway] 进图中重复 ReqEnterScene，已拒绝 player={session.PlayerId}");
                Send(session, Msg.ResEnterScene, new ResEnterScene { Code = ErrorCode.InvalidState });
                return;
            }

            // ② 从这里开始，场景推回来的下行帧（AOI 首帧等）先缓存在会话里，
            //    等 ResEnterScene 入队之后再按序刷出 —— 保证客户端先知道自己的 WorldId。
            session.Entering = true;
        }

        bool entered = false;
        long reserved = 0;

        try
        {
            bool reenter = session.State == SessionState.InScene;

            // ③ 换图：当前部署是单场景单地图，跨图路由没实现，显式拒绝而不是悄悄换 WorldId
            if (reenter && session.MapId > 0 && req.MapId > 0 && session.MapId != req.MapId)
            {
                Send(session, Msg.ResEnterScene, new ResEnterScene { Code = ErrorCode.InvalidState });
                Log.Warn($"[gateway] 不支持跨图进图（当前 {session.MapId}，请求 {req.MapId}）player={session.PlayerId}");
                return;
            }

            // ④ 重复进图（幂等）不能重新拉 Base 快照：
            //    GetSpatial 会把 Base 缓存里的 HP/MP **回满**，重复进图就成了免费回血。
            //    这里只带 PlayerId/MapId，场景侧走"已存在 → 保持原样"的分支。
            SpatialSnapshot snapshot;
            if (reenter)
            {
                snapshot = new SpatialSnapshot
                {
                    PlayerId = session.PlayerId,
                    MapId = req.MapId > 0 ? req.MapId : session.MapId,
                };
            }
            else
            {
                snapshot = await _base.GetSpatialAsync(session.PlayerId, req.MapId, session.SessionEpoch).ConfigureAwait(false);
                if (snapshot == null)
                {
                    Send(session, Msg.ResEnterScene, new ResEnterScene { Code = ErrorCode.PlayerNotFound });
                    return;
                }
            }

            // 同网关和跨网关重连都先找原图。只有没有场景归属时才向 Line 申请。
            var sessions = PlayerSessions.Live;
            var assign = await sessions.RouteAsync(session.PlayerId, session.SessionEpoch).ConfigureAwait(false);
            if (assign == null && !reenter)
            {
                var line = await _scenes.AssignAsync(session.PlayerId, snapshot.MapId, session.SessionEpoch).ConfigureAwait(false);
                reserved = line?.SceneKey ?? 0;
                if (line != null && line.SceneKey != 0 && line.Port > 0 && !string.IsNullOrWhiteSpace(line.Host))
                    assign = await sessions.RouteAsync(session.PlayerId, session.SessionEpoch,
                        new SceneAddress(line.Host, line.Port, line.SceneKey, line.LineId, snapshot.MapId))
                        .ConfigureAwait(false);
            }
            if (assign == null || (req.MapId > 0 && req.MapId != assign.MapId))
            {
                Send(session, Msg.ResEnterScene, new ResEnterScene { Code = ErrorCode.InvalidState });
                return;
            }
            snapshot.MapId = assign.MapId;

            var r = await _scenes.For(assign.Host, assign.Port)
                                .EnterSceneAsync(snapshot, null, 0, assign.SceneKey, session.SessionEpoch).ConfigureAwait(false);
            if (r.Code != ErrorCode.Ok)
            {
                if (r.Code == ErrorCode.SceneFull && reserved == assign.SceneKey)
                    await sessions.ReleaseRouteAsync(session.PlayerId, session.SessionEpoch).ConfigureAwait(false);
                Send(session, Msg.ResEnterScene, new ResEnterScene { Code = r.Code });
                return;
            }

            if (_sessions.GetByPlayer(session.PlayerId) != session) return;
            // 进图成功后即使 TCP 先关闭，邮箱收尾仍需要这条地址完成离场。
            session.SceneHost = assign.Host;
            session.ScenePort = assign.Port;
            session.SceneKey = assign.SceneKey;
            if (session.Conn.IsClosed) return;
            _sessions.MarkInScene(session, r.SceneId, r.WorldId);
            session.LineId = assign.LineId;
            session.MapId = req.MapId > 0 ? req.MapId : snapshot.MapId;

            Send(session, Msg.ResEnterScene, new ResEnterScene
            {
                Code = ErrorCode.Ok,
                WorldId = r.WorldId,
                SceneId = r.SceneId,
                X = r.X,
                Z = r.Z,
            });

            // 跨网关接管可能复用原实体，以场景实时血蓝为准。
            Send(session, Msg.ResPlayerVitals, new ResPlayerVitals
            {
                Hp = r.Hp, MaxHp = r.MaxHp, Mp = r.Mp, MaxMp = r.MaxMp
            });

            entered = true;

            // SceneKey 变了：补报一次聊天路由（场景频道按 SceneKey 过滤）。
            await SendChatRouteAsync(session).ConfigureAwait(false);

            if (reenter)
                Log.Info($"[gateway] re-enter(幂等) player={session.PlayerId} scene={r.SceneId} world={r.WorldId}");
            else
                Log.Info($"[gateway] enter scene ok player={session.PlayerId} scene={r.SceneId} world={r.WorldId}");
        }
        catch (Exception ex)
        {
            Log.Error("[gateway] enter scene failed", ex);
            Send(session, Msg.ResEnterScene, new ResEnterScene { Code = ErrorCode.SystemErr });
        }
        finally
        {
            if (reserved != 0)
                _ = _scenes.CompleteAsync(session.PlayerId, session.SessionEpoch, reserved, entered && session.SceneKey == reserved);
            // ④ 进图结束：失败就丢弃缓冲；成功则把 AOI 等帧按到达顺序刷出去
            FlushEnterBuffer(session, entered);
        }
    }

    /// <summary>
    /// 进图缓冲的收尾。**必须在 ResEnterScene 已经入队之后调用**，
    /// 这样才能保证客户端先收到 ResEnterScene、再收到任何 SceneDownlink 推送。
    /// </summary>
    private static void FlushEnterBuffer(Session session, bool deliver)
    {
        lock (session.EnterGate)
        {
            session.Entering = false;

            if (deliver)
            {
                while (session.EnterBuffer.Count > 0)
                {
                    var (msgId, frame) = session.EnterBuffer.Dequeue();
                    bool accepted;
                    try { accepted = SendSceneFrame(session, msgId, frame, frame.Length, false); }
                    catch (Exception) { accepted = false; }
                    if (accepted) continue;
                    // 缓冲时已回 ACK，刷出失败只能在网关本地记录并恢复该连接。
                    Interlocked.Increment(ref Metrics.EnterFlushFailed);
                    if (!Msg.IsDiscardableDownlink(msgId))
                    {
                        Interlocked.Increment(ref Metrics.EnterFlushCritical);
                        session.Conn.Close();
                    }
                }
            }

            session.EnterBuffer.Clear();
            session.EnterBufferBytes = 0;

            long dropped = Interlocked.Exchange(ref session.EnterBufferDropped, 0);
            if (dropped > 0)
                Log.Warn($"[gateway] 进图缓冲超上限，丢弃 {dropped} 帧 player={session.PlayerId}");
        }
    }
    // ---------------------------------------------------------------- 战斗

    private async Task HandleCastAsync(Session session, ReqCast req)
    {
        if (session.State != SessionState.InScene)
        {
            Send(session, Msg.ResCast, new ResCast { Code = ErrorCode.InvalidState, SkillId = req.SkillId });
            return;
        }

        // 先把"点移动"时攒下的待发移动刷出去，再施法。
        // 否则移动还在 50ms 合并窗口里，场景会用旧位置做距离校验 → 误判 OutOfRange。
        await FlushPendingMoveAsync(session).ConfigureAwait(false);
        int code = await _scenes.For(session.SceneHost, session.ScenePort).CastAsync(session.PlayerId, req.SkillId, req.TargetWorldId, session.SceneKey, session.SessionEpoch).ConfigureAwait(false);
        if (code != ErrorCode.Ok)
            Send(session, Msg.ResCast, new ResCast { Code = code, SkillId = req.SkillId, TargetWorldId = req.TargetWorldId });
    }

    private async Task HandleAttackAsync(Session session, ReqAttack req)
    {
        if (session.State != SessionState.InScene) return;

        await FlushPendingMoveAsync(session).ConfigureAwait(false);
        await _scenes.For(session.SceneHost, session.ScenePort).AttackAsync(session.PlayerId, req.TargetWorldId, session.SceneKey, session.SessionEpoch).ConfigureAwait(false);
    }

    private async Task HandlePickupAsync(Session session, ReqPickup req)
    {
        if (session.State != SessionState.InScene)
        {
            Send(session, Msg.ResPickup, new ResPickup { Code = ErrorCode.InvalidState });
            return;
        }

        await FlushPendingMoveAsync(session).ConfigureAwait(false);
        int code = await _scenes.For(session.SceneHost, session.ScenePort).PickupAsync(session.PlayerId, req.DropWorldId, session.SceneKey, session.SessionEpoch).ConfigureAwait(false);
        if (code != ErrorCode.Ok)
            Send(session, Msg.ResPickup, new ResPickup { Code = code });
    }

    // ---------------------------------------------------------------- 收尾
    private void HandleMoveTo(Session session, ReqMoveTo req)
    {
        if (session.State != SessionState.InScene)
        {
            Metrics.MoveReject();
            return;
        }

        // 不立即发 RPC：只记录最新目标，由 FlushPendingMoves 每 50ms 合并发送。
        // 客户端 10~20Hz 的移动输入如果逐条转发，网关会为每个包付一次 Task.Run+RPC。
        lock (session.MoveGate)
        {
            session.PendingMoveX = req.X;
            session.PendingMoveZ = req.Z;
            session.MovePending = true;
        }

        Interlocked.Increment(ref _moveIn);
    }

    /// <summary>
    /// 内部消息 id：让会话消费者去刷"待发移动"。
    /// 不经过协议层，永远不会发到客户端（只在这个进程的会话邮箱里流转）。
    /// </summary>
    private const uint InternalFlushMove = 0xFFFF_0001;

    /// <summary>
    /// 把各会话待发的移动目标合并成每会话一条 RPC（由 50ms 循环调用）。
    /// <para>
    /// **不再在这里直接发 RPC**：那样会和会话消费者的命令发送并发，
    /// 两条 RPC 抢同一把发送锁，顺序由线程池决定 → "移动"可能晚于"施法"到达场景。
    /// 现在只往会话邮箱投一条内部消息，由**同一个消费者**按队列顺序执行。
    /// </para>
    /// </summary>
    public int FlushPendingMoves()
    {
        int posted = 0;

        foreach (var s in _sessions.All)
        {
            if (s.PlayerId == 0 || s.State != SessionState.InScene) continue;

            lock (s.MoveGate)
            {
                if (!s.MovePending || s.MoveFlushPosted) continue;
                s.MoveFlushPosted = true;     // 已经投过，等消费者处理完再投
            }

            if (!s.Mailbox.Post(InternalFlushMove, null))
            {
                lock (s.MoveGate) s.MoveFlushPosted = false;
                continue;
            }
            TryDrain(s);
            posted++;
        }

        return posted;
    }

    /// <summary>
    /// 把该会话待发的移动合并成一条 RPC 并**等它完成**。
    /// 调用点在会话消费者里，所以"移动 → 命令"的发送顺序是确定的。
    /// </summary>
    private async Task FlushPendingMoveAsync(Session session)
    {
        float x, z;
        lock (session.MoveGate)
        {
            session.MoveFlushPosted = false;
            if (!session.MovePending) return;
            session.MovePending = false;
            x = session.PendingMoveX;
            z = session.PendingMoveZ;
        }

        try
        {
            await _scenes.For(session.SceneHost, session.ScenePort).MoveToAsync(session.PlayerId, x, z, session.SceneKey, session.SessionEpoch).ConfigureAwait(false);
            Interlocked.Increment(ref _moveOut);
        }
        catch (Exception ex)
        {
            Log.Warn($"[gateway] 刷移动失败 pid={session.PlayerId}: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- 下行

    public void Send(long playerId, uint msgId, IMessage msg)
    {
        var session = _sessions.GetByPlayer(playerId);
        if (session == null) return;
        Send(session, msgId, msg);
    }

    public void Broadcast(IReadOnlyList<long> playerIds, uint msgId, IMessage msg)
    {
        // 编码一次，多人复用同一个 byte[]
        byte[] frame = EncodeFrame(msgId, msg);
        if (frame == null) return;

        for (int i = 0; i < playerIds.Count; i++)
        {
            var session = _sessions.GetByPlayer(playerIds[i]);
            session?.Conn.Send(frame);
        }

        Metrics.Broadcast();
    }


    // 取旧连接引用并核对代次。禁止对新登录的连接执行旧事件的恢复指令。
    public void ResyncIfCurrent(long playerId, long epoch)
    {
        var session = _sessions.GetByPlayer(playerId);
        if (epoch > 0 && session?.SessionEpoch == epoch && session.PlayerId == playerId)
            session.Conn?.Close();
    }

    // ---------------------------------------------------------------- 场景远程推送

    /// <summary>
    /// 场景进程推来的原始包体，网关只负责套上帧头写回客户端。
    /// <para>这里不做任何业务判断——网关在这一步是纯粹的"管道"。</para>
    /// </summary>
    public void PushRaw(long playerId, uint msgId, byte[] body, int bodyLen = -1, long sessionEpoch = 0)
        => TryPushRaw(playerId, msgId, body, bodyLen, sessionEpoch);

    private static long _pushInvalid, _pushEntryLimit, _pushClosed, _pushFrames, _pushBytes;
    public static string PushRefusalStats =>
        $"pushInvalid={Interlocked.Read(ref _pushInvalid)} pushEntryLimit={Interlocked.Read(ref _pushEntryLimit)} " +
        $"pushClosed={Interlocked.Read(ref _pushClosed)} pushFrameLimit={Interlocked.Read(ref _pushFrames)} pushByteLimit={Interlocked.Read(ref _pushBytes)}";

    private static bool SendSceneFrame(Session session, uint msgId, byte[] frame, int length, bool pooled)
    {
        // 在入队位置区分关闭与满队列。字节超限本身会关闭连接，事后检查 IsClosed 会归错原因。
        var result = Msg.IsDiscardableDownlink(msgId)
            ? session.Conn.EnqueueFrame(frame, length, pooled)
            : session.Conn.EnqueueCritical(frame, length, pooled, ordered: true);
        switch (result)
        {
            case TcpConnection.Admission.Accepted: return true;
            case TcpConnection.Admission.Closed: Interlocked.Increment(ref _pushClosed); break;
            case TcpConnection.Admission.FrameLimit: Interlocked.Increment(ref _pushFrames); break;
            case TcpConnection.Admission.ByteLimit: Interlocked.Increment(ref _pushBytes); break;
            default: Interlocked.Increment(ref _pushInvalid); break;
        }
        return false;
    }

    public PushResult TryPushItem(GatewayPushItem item)
        => PushFrame(item.PlayerId, item.MsgId, item.Body, item.BodyLen, item.SessionEpoch, item.ProbeStamp);

    public PushResult TryPushRaw(long playerId, uint msgId, byte[] body, int bodyLen, long sessionEpoch)
        => PushFrame(playerId, msgId, body, bodyLen, sessionEpoch, 0);

    private PushResult PushFrame(long playerId, uint msgId, byte[] body, int bodyLen, long sessionEpoch, int probe)
    {
        var session = _sessions.GetByPlayer(playerId);
        if (session?.Conn == null || session.Conn.IsClosed ||
            sessionEpoch != 0 && sessionEpoch != session.SessionEpoch) return PushResult.Stale;
        if (bodyLen < -1 || bodyLen > (body?.Length ?? 0))
        {
            Interlocked.Increment(ref _pushInvalid);
            return PushResult.Rejected;
        }
        if (bodyLen <= 0) bodyLen = body?.Length ?? 0;
        int frameLen = FrameHeader.Size + bodyLen;

        // 进图期间先缓存：否则 AOI 首帧（数据面 7002）可能抢在 ResEnterScene（控制面）之前到达客户端，
        // 客户端会先收到一堆实体、后知道自己的 WorldId。
        lock (session.EnterGate)
        {
            // 等待进图缓冲刷出时会话可能已经切换，旧推送不能进入新连接的发送队列。
            if (session.Conn.IsClosed || sessionEpoch != 0 && sessionEpoch != session.SessionEpoch)
                return PushResult.Stale;
            if (session.Entering)
            {
                // 不驱逐已被确认的事件。缓冲区耗尽时拒绝新帧，必要事件触发代次保护的恢复。
                if (session.EnterBufferBytes + frameLen > Session.EnterBufferLimit)
                {
                    Interlocked.Increment(ref session.EnterBufferDropped);
                    Interlocked.Increment(ref _pushEntryLimit);
                    return PushResult.Rejected;
                }
                var buffered = new byte[frameLen];
                WriteFrame(buffered, frameLen, msgId, body, bodyLen, probe);

                session.EnterBuffer.Enqueue((msgId, buffered));
                session.EnterBufferBytes += buffered.Length;
                Metrics.EnterBufferedInc();

                return PushResult.Accepted;
            }

            // 非进图：从 ArrayPool 租帧缓冲，发送完成后由 TcpConnection 归还（省掉每次推送一次 new byte[]）
            var frame = ArrayPool<byte>.Shared.Rent(frameLen);
            WriteFrame(frame, frameLen, msgId, body, bodyLen, probe);

            return SendSceneFrame(session, msgId, frame, frameLen, true)
                ? PushResult.Accepted : PushResult.Rejected;
        }
    }

    private static void WriteFrame(byte[] frame, int frameLen, uint msgId, byte[] body, int bodyLen, int probe)
    {
        bool measure = probe is > 0 and <= 65536 && DownlinkProbe.Enabled;
        var header = new FrameHeader(
            (uint)frameLen, msgId, measure ? (ushort)(probe - 1) : (ushort)0, FrameHeader.CurrentVersion,
            (byte)Channel.Reliable, measure ? DownlinkProbe.Flag : (byte)0, measure ? DownlinkProbe.Now : (ushort)0);
        header.WriteTo(frame);

        if (bodyLen > 0) Buffer.BlockCopy(body, 0, frame, FrameHeader.Size, bodyLen);
    }
    /// <summary>
    /// 高频状态/表现包：**允许丢**（丢了下一次同步会补上）。
    /// 其余消息（交易/邮件/背包/选角/进图）一律走关键队列，不丢。
    /// <para>
    /// 判据统一在 <see cref="Msg.IsDiscardableDownlink"/>：场景侧的拥塞降频
    /// 和网关侧的队列分级必须用同一张表，否则会出现"场景认为可丢、网关当关键消息堵死"。
    /// </para>
    /// </summary>
    private static void SendFrame(Session session, uint msgId, byte[] frame)
        => SendFrame(session, msgId, frame, frame.Length, pooled: false);

    private static bool SendFrame(Session session, uint msgId, byte[] frame, int length, bool pooled)
        => Msg.IsDiscardableDownlink(msgId)
            ? session.Conn.Send(frame, length, pooled)
            : session.Conn.SendCritical(frame, length, pooled);

    public void Send(Session session, uint msgId, IMessage msg)
    {
        if (session == null || session.Conn == null || session.Conn.IsClosed) return;

        byte[] frame = EncodeFrame(msgId, msg);
        if (frame != null) SendFrame(session, msgId, frame);
    }

    private byte[] EncodeFrame(uint msgId, IMessage msg)   // 调试：encode 失败要能看见
    {
        var scratch = _scratch ??= new byte[FrameHeader.MaxFrameLength];
        int n = _codec.Encode(msgId, 0, Channel.Reliable, msg, scratch);
        if (n <= 0)
        {
            Log.Warn($"[gateway] encode 0x{msgId:X8} overflow");
            return null;
        }

        var frame = new byte[n];
        Buffer.BlockCopy(scratch, 0, frame, 0, n);
        return frame;
    }

    // ---------------------------------------------------------------- 心跳/超时

    private async Task SweeperLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }

            long now = FrameClock.NowMs;

            // 1) 超时会话
            foreach (var s in _sessions.CollectTimedOut(now, MmoConst.SessionTimeoutMs))
            {
                Log.Info($"[gateway] session timeout account={s.AccountId} player={s.PlayerId}");
                Kick(s, ErrorCode.Timeout, "心跳超时");
            }

            // 2) 已关闭连接对应的会话（兜底，防止连接先断而会话未清）
            foreach (var s in _sessions.All)
            {
                if (s.Conn != null && s.Conn.IsClosed) Kick(s, ErrorCode.Ok, null);
            }

            // 3) 聊天路由周期续约（5 分钟一次；Chat 重启后靠它补回在线表）
            try { await RenewChatRoutesAsync().ConfigureAwait(false); }
            catch (Exception ex) { Log.Warn($"[gateway] 聊天路由续约失败：{ex.Message}"); }
        }
    }

    // 接管后只关闭旧连接，不能向聊天、场景或 Base 发送新用户的下线通知。
    private void Revoke(Session s)
    {
        Interlocked.Exchange(ref s.OfflineStarted, 1);
        if (!s.Conn.IsClosed)
        {
            Metrics.Kicked++;
            Send(s, Msg.NotifyKick, new NotifyKick { Reason = ErrorCode.AlreadyOnline, Message = "角色在别处登录" });
            s.Conn.Close();
        }
        _sessions.Remove(s);
    }

    public async Task RefreshSessionAsync(Session s)
    {
        try
        {
            if (!await PlayerSessions.Live.RefreshAsync(s.PlayerId, s.SessionEpoch).ConfigureAwait(false))
            {
                Revoke(s);
                return;
            }
            Interlocked.Exchange(ref s.LastLeaseMs, Environment.TickCount64);
            if (s.SceneHost != null && !s.Conn.IsClosed)
                _scenes.For(s.SceneHost, s.ScenePort).Touch(s.PlayerId, s.SceneKey, s.SessionEpoch);
        }
        catch (Exception ex)
        {
            Log.Warn($"[gateway] 会话续租失败 pid={s.PlayerId}: {ex.Message}");
            if (Environment.TickCount64 - Interlocked.Read(ref s.LastLeaseMs) >= PlayerSessions.LeaseSeconds * 1000L)
            {
                _sessions.Remove(s);
                s.Conn.Close();
            }
        }
    }

    private void Kick(Session s, int reason, string message)
    {
        if (s == null) return;

        if (reason != ErrorCode.Ok && s.Conn != null && !s.Conn.IsClosed)
        {
            Send(s, Msg.NotifyKick, new NotifyKick { Reason = reason, Message = message });
        }

        s.Conn?.Close();
        if (_sessions.GetByConn(s.Conn.Id) == s) TryDrain(s);
    }

    private async Task NotifyOfflineAsync(Session s)
    {
        try
        {
            await s.Business.Barrier.ConfigureAwait(false);
            if (!await PlayerSessions.Live.IsCurrentAsync(s.PlayerId, s.SessionEpoch).ConfigureAwait(false)) return;
            if (_sessions.GetByPlayer(s.PlayerId) != null) return;
            if (s.SceneHost != null &&
                !await _scenes.For(s.SceneHost, s.ScenePort).LeaveAsync(s.PlayerId, LeaveReason.Disconnect, s.SceneKey, s.SessionEpoch))
                Log.Error($"[gateway] 离场未受理，等待场景超时回收 pid={s.PlayerId} epoch={s.SessionEpoch}");
            _base.MarkOffline(s.PlayerId, s.SessionEpoch);
            SendChatLeave(s);
            NotifyCenterOnline(s, false);
        }
        catch (Exception ex) { Log.Warn($"[gateway] 离线通知失败 pid={s.PlayerId}: {ex.Message}"); }
    }
}
