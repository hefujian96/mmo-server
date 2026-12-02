using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Core.Timing;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Server.Gateway.Net;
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
    private readonly ISceneService _scene;

    [ThreadStatic] private static byte[] _scratch;
    [ThreadStatic] private static byte[] _scratchShared;

    private CancellationTokenSource _cts;

    public SessionManager Sessions => _sessions;
    public int Port => _server.Port;

    private readonly IAssetService _assets;

    public GatewayService(int port, IAuthService auth, IBaseService baseSvc, ISceneService scene,
                          IAssetService assets = null)
    {
        _registry = MessageRegistry.CreateDefault();
        _codec = new ProtobufNetCodec(_registry);
        _auth = auth;
        _base = baseSvc;
        _scene = scene;
        _assets = assets;

        _server = new TcpServer(port);
        _server.OnAccepted = OnAccepted;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(() => SweeperLoopAsync(_cts.Token));
        await _server.RunAsync(_cts.Token).ConfigureAwait(false);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _server.Stop();
    }

    // ---------------------------------------------------------------- 连接

    private void OnAccepted(TcpConnection conn)
    {
        var session = _sessions.OnConnected(conn);
        conn.OnFrame = OnFrame;
        Log.Info($"[gateway] +conn {conn.Id} from {conn.RemoteAddress} (total={_sessions.Count})");
    }

    // ---------------------------------------------------------------- 上行

    private void OnFrame(TcpConnection conn, in FrameHeader header, ReadOnlySpan<byte> payload)
    {
        var session = _sessions.GetByConn(conn.Id);
        if (session == null) return;

        session.LastRecvMs = FrameClock.NowMs;

        if (!session.Limiter.TryTake())
        {
            Metrics.RateLimit();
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

        // 分发是同步的（消息已解码成对象），异步业务在后面 fire-and-forget
        try
        {
            Dispatch(session, header.MsgId, msg);
        }
        catch (Exception ex)
        {
            Log.Error($"[gateway] dispatch 0x{header.MsgId:X8} failed", ex);
        }
    }

    private void Dispatch(Session session, uint msgId, IMessage msg)
    {
        switch (msgId)
        {
            case var _ when msgId == Msg.ReqHeartbeat:
                Send(session, Msg.ResHeartbeat, new ResHeartbeat { ServerTimeMs = FrameClock.NowMs });
                break;

            case var _ when msgId == Msg.ReqAuth:
                HandleAuth(session, (ReqAuth)msg);
                break;

            case var _ when msgId == Msg.ReqPlayerList:
                HandlePlayerList(session);
                break;

            case var _ when msgId == Msg.ReqSelectPlayer:
                HandleSelectPlayer(session, (ReqSelectPlayer)msg);
                break;

            case var _ when msgId == Msg.ReqEnterScene:
                HandleEnterScene(session, (ReqEnterScene)msg);
                break;

            case var _ when msgId == Msg.ReqMoveTo:
                HandleMoveTo(session, (ReqMoveTo)msg);
                break;

            // ---- M4：全局服务（统一转发到 RPC）----
            case var _ when GatewayGlobalMap.ContainsKey(msgId):
                HandleGlobal(session, msgId, msg);
                break;

            // ---- M3：物品 ----
            case var _ when msgId == Msg.ReqPullBackpack:
                HandlePullBackpack(session);
                break;

            case var _ when msgId == Msg.ReqEquip:
                HandleEquip(session, (ReqEquip)msg);
                break;

            case var _ when msgId == Msg.ReqUnequip:
                HandleUnequip(session, (ReqUnequip)msg);
                break;

            case var _ when msgId == Msg.ReqDestroyItem:
                HandleDestroyItem(session, (ReqDestroyItem)msg);
                break;

            // ---- M2：战斗 ----
            case var _ when msgId == Msg.ReqCast:
                HandleCast(session, (ReqCast)msg);
                break;

            case var _ when msgId == Msg.ReqAttack:
                HandleAttack(session, (ReqAttack)msg);
                break;

            case var _ when msgId == Msg.ReqPickup:
                HandlePickup(session, (ReqPickup)msg);
                break;

            default:                Log.Debug($"[gateway] unhandled msg 0x{msgId:X8}");
                break;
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
            old.Conn.Close();
            _sessions.Remove(old);
            Log.Info($"[gateway] kick old session of account {result.AccountId}");
        }

        Send(session, Msg.ResAuth, new ResAuth
        {
            Code = ErrorCode.Ok,
            AccountId = result.AccountId,
        });

        Log.Info($"[gateway] auth ok account={result.AccountId} conn={session.Conn.Id}");
    }

    private void HandlePlayerList(Session session)
    {
        if (session.State < SessionState.Authed)
        {
            Send(session, Msg.ResPlayerList, new ResPlayerList { Code = ErrorCode.NotAuthed, Players = Array.Empty<PlayerBrief>() });
            return;
        }

        _ = Task.Run(async () =>
        {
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
        });
    }

    private void HandleSelectPlayer(Session session, ReqSelectPlayer req)
    {
        if (session.State < SessionState.Authed)
        {
            Send(session, Msg.ResSelectPlayer, new ResSelectPlayer { Code = ErrorCode.NotAuthed });
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var r = await _base.SelectPlayerAsync(req.PlayerId).ConfigureAwait(false);
                if (r.Code != ErrorCode.Ok)
                {
                    Send(session, Msg.ResSelectPlayer, new ResSelectPlayer { Code = r.Code });
                    return;
                }

                var old = _sessions.BindPlayer(session, req.PlayerId);
                if (old != null && old != session)
                {
                    Metrics.Kicked++;
                    Send(old, Msg.NotifyKick, new NotifyKick { Reason = ErrorCode.AlreadyOnline, Message = "角色在别处登录" });
                    old.Conn.Close();
                    _sessions.Remove(old);
                }

                Send(session, Msg.ResSelectPlayer, new ResSelectPlayer
                {
                    Code = ErrorCode.Ok,
                    Player = r.Player,
                    Hp = r.Hp,
                    MaxHp = r.MaxHp,
                    Mp = r.Mp,
                    MaxMp = r.MaxMp,
                });
            }
            catch (Exception ex)
            {
                Log.Error("[gateway] select player failed", ex);
                Send(session, Msg.ResSelectPlayer, new ResSelectPlayer { Code = ErrorCode.SystemErr });
            }
        });
    }

    private void HandleEnterScene(Session session, ReqEnterScene req)
    {
        if (session.State < SessionState.InBase)
        {
            Send(session, Msg.ResEnterScene, new ResEnterScene { Code = ErrorCode.InvalidState });
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var snapshot = await _base.GetSpatialAsync(session.PlayerId, req.MapId).ConfigureAwait(false);
                if (snapshot == null)
                {
                    Send(session, Msg.ResEnterScene, new ResEnterScene { Code = ErrorCode.PlayerNotFound });
                    return;
                }

                var r = await _scene.EnterSceneAsync(snapshot).ConfigureAwait(false);
                if (r.Code != ErrorCode.Ok)
                {
                    Send(session, Msg.ResEnterScene, new ResEnterScene { Code = r.Code });
                    return;
                }

                _sessions.MarkInScene(session, r.SceneId, r.WorldId);

                Send(session, Msg.ResEnterScene, new ResEnterScene
                {
                    Code = ErrorCode.Ok,
                    WorldId = r.WorldId,
                    SceneId = r.SceneId,
                    X = r.X,
                    Z = r.Z,
                });

                Send(session, Msg.ResPlayerVitals, new ResPlayerVitals
                {
                    Hp = snapshot.Hp,
                    MaxHp = snapshot.MaxHp,
                    Mp = snapshot.Mp,
                    MaxMp = snapshot.MaxMp,
                });

                Log.Info($"[gateway] enter scene ok player={session.PlayerId} scene={r.SceneId} world={r.WorldId}");
            }
            catch (Exception ex)
            {
                Log.Error("[gateway] enter scene failed", ex);
                Send(session, Msg.ResEnterScene, new ResEnterScene { Code = ErrorCode.SystemErr });
            }
        });
    }

    // ---------------------------------------------------------------- M3 物品

    private void HandlePullBackpack(Session session)
    {
        if (session.State < SessionState.InBase || _assets == null)
        {
            Send(session, Msg.ResBackpack, new ResBackpack { Code = ErrorCode.InvalidState });
            return;
        }

        Send(session, Msg.ResBackpack, _assets.GetBackpack(session.PlayerId));
    }

    private void HandleEquip(Session session, ReqEquip req)
    {
        if (_assets == null) return;

        string trace = Trace.Next();
        int code = _assets.Equip(session.PlayerId, req.InstanceId, trace);

        _assets.GetEquipSummary(session.PlayerId, out int atk, out int def, out int mhp);
        Send(session, Msg.ResEquip, new ResEquip
        {
            Code = code,
            InstanceId = req.InstanceId,
            Attack = atk,
            Defense = def,
            MaxHp = mhp,
        });
    }

    private void HandleUnequip(Session session, ReqUnequip req)
    {
        if (_assets == null) return;

        string trace = Trace.Next();
        int code = _assets.Unequip(session.PlayerId, req.Slot, trace);

        Send(session, Msg.ResUnequip, new ResUnequip { Code = code, Slot = req.Slot });
    }

    private void HandleDestroyItem(Session session, ReqDestroyItem req)
    {
        if (_assets == null) return;

        string trace = Trace.Next();
        int code = _assets.Destroy(session.PlayerId, req.InstanceId, req.Num, trace);

        Send(session, Msg.ResDestroyItem, new ResDestroyItem
        {
            Code = code,
            InstanceId = req.InstanceId,
            Remain = 0,
        });
    }

    // ---------------------------------------------------------------- M2 战斗

    private void HandleCast(Session session, ReqCast req)
    {
        if (session.State != SessionState.InScene)
        {
            Send(session, Msg.ResCast, new ResCast { Code = ErrorCode.InvalidState, SkillId = req.SkillId });
            return;
        }

        _scene.Cast(session.PlayerId, req.SkillId, req.TargetWorldId);
    }

    private void HandleAttack(Session session, ReqAttack req)
    {
        if (session.State != SessionState.InScene) return;
        _scene.Attack(session.PlayerId, req.TargetWorldId);
    }

    private void HandlePickup(Session session, ReqPickup req)
    {
        if (session.State != SessionState.InScene)
        {
            Send(session, Msg.ResPickup, new ResPickup { Code = ErrorCode.InvalidState });
            return;
        }

        _scene.Pickup(session.PlayerId, req.DropWorldId);
    }

    // ---------------------------------------------------------------- 收尾
    private void HandleMoveTo(Session session, ReqMoveTo req)
    {
        if (session.State != SessionState.InScene)
        {
            Metrics.MoveReject();
            return;
        }

        // 场景侧还要做一次权威校验；这里只挡明显非法值
        if (float.IsNaN(req.X) || float.IsNaN(req.Z) ||
            MathF.Abs(req.X) > MmoConst.MapHalfSize || MathF.Abs(req.Z) > MmoConst.MapHalfSize)
        {
            Metrics.MoveReject();
            return;
        }

        try
        {
            _scene.MoveTo(session.PlayerId, req.X, req.Z);
        }
        catch (Exception ex)
        {
            Log.Error("[gateway] move failed", ex);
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


    // ---------------------------------------------------------------- M5：场景远程推送

    /// <summary>
    /// 场景进程推来的原始包体，网关只负责套上帧头写回客户端。
    /// <para>这里不做任何业务判断——网关在这一步是纯粹的"管道"。</para>
    /// </summary>
    public void PushRaw(long playerId, uint msgId, byte[] body)
    {
        var session = _sessions.GetByPlayer(playerId);
        if (session?.Conn == null || session.Conn.IsClosed) return;

        int bodyLen = body?.Length ?? 0;
        var frame = new byte[FrameHeader.Size + bodyLen];

        var header = new FrameHeader(
            (uint)frame.Length, msgId, 0, FrameHeader.CurrentVersion, (byte)Channel.Reliable, 0, 0);
        header.WriteTo(frame);

        if (bodyLen > 0) Buffer.BlockCopy(body, 0, frame, FrameHeader.Size, bodyLen);

        session.Conn.Send(frame);
    }
    public void Send(Session session, uint msgId, IMessage msg)
    {
        if (session == null || session.Conn == null || session.Conn.IsClosed) return;

        byte[] frame = EncodeFrame(msgId, msg);
        if (frame != null) session.Conn.Send(frame);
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

        if (s.PlayerId != 0)
        {
            try { _scene.LeaveScene(s.PlayerId, LeaveReason.Disconnect); } catch { }
            try { _base.MarkOffline(s.PlayerId); } catch { }
        }

        _sessions.Remove(s);
    }
}
