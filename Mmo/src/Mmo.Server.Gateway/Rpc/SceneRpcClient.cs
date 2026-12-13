using System;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Gateway.Rpc;

/// <summary>
/// 指向**某一个场景进程**的远程客户端。
///
/// <para>
/// 和以前的区别：以前是"按服务名 scene 发现一个实例"，多场景时不同网关会连到
/// 不同进程，同一个玩家的指令会打到没有他实体的场景。
/// 现在由 <see cref="SceneRouter"/> 按 Line 服务分配的结果，为每个场景地址
/// 维护一个客户端；每个请求都带 <see cref="RpcEnvelope.SceneKey"/>，
/// 场景进程据此路由到自己托管的那条线。
/// </para>
/// </summary>
public sealed class SceneRpcClient : ISceneService
{
    private const int TimeoutMs = 3000;
    private const int EnterTimeoutMs = 6500;   // 比场景侧 5000ms 多 1.5s，避免网关先超时

    private readonly RpcClient _client;

    // 每个场景地址共用客户端。批量掉线不能占满同一端点上的进场、移动和离场请求额度。
    private const int LeaveConcurrency = RpcClient.MaxInFlight / 4;
    private readonly SemaphoreSlim _leaveSlots = new(LeaveConcurrency, LeaveConcurrency);

    /// <summary>本网关的回推地址：进场景时告诉场景"这个玩家的推送发回我这里"。</summary>
    private readonly string _pushHost;
    private readonly int _pushPort;

    public SceneRpcClient(string pushHost, int pushPort, string sceneHost, int scenePort)
    {
        _pushHost = pushHost;
        _pushPort = pushPort;
        _client = RpcClient.ForEndpoint("scene", sceneHost, scenePort);
    }

    public async Task<EnterSceneResult> EnterSceneAsync(SpatialSnapshot s, string pushHost = null, int pushPort = 0,
                                                        long sceneKey = 0, long sessionEpoch = 0)
    {
        var req = new RpcEnterSceneReq
        {
            PlayerId = s.PlayerId,
            AccountId = s.AccountId,
            Name = s.Name,
            Level = s.Level,
            Exp = s.Exp,
            Hp = s.Hp,
            MaxHp = s.MaxHp,
            Mp = s.Mp,
            MaxMp = s.MaxMp,
            MapId = s.MapId,
            X = s.X,
            Z = s.Z,
            // 没显式指定就用本网关自己的地址
            PushHost = string.IsNullOrEmpty(pushHost) ? _pushHost : pushHost,
            PushPort = pushPort > 0 ? pushPort : _pushPort,
        };

        try
        {
            var resp = await _client.CallAsync(RpcMethod.EnterScene, req, EnterTimeoutMs,
                idempotent: false, opId: RpcCodec.MakeOpId(s.PlayerId, s.AccountId, Trace.Next()),
                sceneKey: sceneKey, sessionEpoch: sessionEpoch).ConfigureAwait(false);

            if (resp.Code != 0)
                return new EnterSceneResult { Code = resp.Code };

            var r = RpcCodec.Deserialize<RpcEnterSceneResp>(resp.Payload);
            return new EnterSceneResult
            {
                Code = r.Code,
                WorldId = r.WorldId,
                SceneId = r.SceneId,
                X = r.X,
                Z = r.Z,
                Hp = r.Hp, MaxHp = r.MaxHp, Mp = r.Mp, MaxMp = r.MaxMp,
            };
        }
        catch (Exception ex)
        {
            Log.Error("[scene-rpc] EnterScene 失败", ex);
            return new EnterSceneResult { Code = ErrorCode.SystemErr };
        }
    }

    public void LeaveScene(long playerId, LeaveReason reason, long sceneKey = 0, long sessionEpoch = 0)
        => _ = LeaveAsync(playerId, reason, sceneKey, sessionEpoch);

    public async Task<bool> LeaveAsync(long pid, LeaveReason reason, long key, long epoch)
    {
        string op = RpcCodec.MakeOpId(pid, 0, Trace.Next());
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay((50 << attempt) + Random.Shared.Next(50));
            // 在发起 RPC 前异步等待，有界超时沿用原重试次数，退避期间不持有名额。
            if (!await _leaveSlots.WaitAsync(1500).ConfigureAwait(false)) continue;
            try
            {
                var reply = await _client.CallAsync(RpcMethod.LeaveScene,
                    new RpcLeaveSceneReq { Reason = (byte)reason }, 1500, opId: op, sceneKey: key, sessionEpoch: epoch);
                if (reply.Code == 0) return true;
                if (reply.Code < 500) break;
            }
            catch (Exception ex) { Log.Warn($"[scene-rpc] leave pid={pid} {ex.Message}"); }
            finally { _leaveSlots.Release(); }
        }
        return false;
    }

    public void MoveTo(long playerId, float x, float z, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.MoveTo, new RpcMoveReq { X = x, Z = z }, playerId, sceneKey, sessionEpoch);

    public void Cast(long playerId, int skillId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.CastSkill, new RpcCastReq { SkillId = skillId, TargetWorldId = targetWorldId }, playerId, sceneKey, sessionEpoch);

    public void Attack(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.MeleeAttack, new RpcTargetReq { TargetWorldId = targetWorldId }, playerId, sceneKey, sessionEpoch);

    public void Pickup(long playerId, long dropWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.PickupDrop, new RpcTargetReq { TargetWorldId = dropWorldId }, playerId, sceneKey, sessionEpoch);

    // 移动、普攻仍按序单向投递。施法、拾取等待邮箱受理结果，最终业务回包由地图发送。
    public Task MoveToAsync(long playerId, float x, float z, long sceneKey = 0, long sessionEpoch = 0)
        => CallOrdered(RpcMethod.MoveTo, new RpcMoveReq { X = x, Z = z }, playerId, sceneKey, sessionEpoch);

    public Task<int> CastAsync(long playerId, int skillId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => AdmitAsync(RpcMethod.CastSkill, new RpcCastReq { SkillId = skillId, TargetWorldId = targetWorldId }, playerId, sceneKey, sessionEpoch);

    public Task AttackAsync(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => CallOrdered(RpcMethod.MeleeAttack, new RpcTargetReq { TargetWorldId = targetWorldId }, playerId, sceneKey, sessionEpoch);

    public Task<int> PickupAsync(long playerId, long dropWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => AdmitAsync(RpcMethod.PickupDrop, new RpcTargetReq { TargetWorldId = dropWorldId }, playerId, sceneKey, sessionEpoch);

    private async Task<int> AdmitAsync(RpcMethod method, IMessage req, long pid, long sceneKey, long epoch)
    {
        var response = await _client.CallAsync(method, req, TimeoutMs,
            opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()), sceneKey: sceneKey, sessionEpoch: epoch);
        if (response.Code == 0) return ErrorCode.Ok;
        Metrics.RateLimit();
        return response.Code == 503 ? ErrorCode.RateLimited : ErrorCode.Timeout;
    }

    private async Task CallOrdered(RpcMethod method, IMessage req, long pid, long sceneKey, long sessionEpoch)
    {
        try
        {
            bool sent = await _client.PostAsync(method, req, TimeoutMs,
                opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()), sceneKey: sceneKey, sessionEpoch: sessionEpoch).ConfigureAwait(false);
            if (!sent) Metrics.RateLimit();
        }
        catch (Exception ex)
        {
            Log.Warn($"[scene-rpc] {method} 有序发送异常 pid={pid}: {ex.Message}");
        }
    }

    public void SetTarget(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.SetTargetId, new RpcTargetReq { TargetWorldId = targetWorldId }, playerId, sceneKey, sessionEpoch);

    /// <summary>背压反馈：告诉场景该玩家的下行拥塞等级。</summary>
    public void SetCongestion(long playerId, byte level, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.SetCongestion, new RpcCongestionReq { PlayerId = playerId, Level = level }, playerId, sceneKey, sessionEpoch);

    /// <summary>存活心跳：场景据此刷新 TTL，防止网关崩溃后留下幽灵。</summary>
    public void Touch(long playerId, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.SceneTouch, new RpcAck(), playerId, sceneKey, sessionEpoch);

    /// <summary>在线数由场景上报；网关本地不维护（避免两边不一致）。</summary>
    public int OnlinePlayers => -1;

    /// <summary>
    /// 单向通知：只等帧写进 socket，不等场景回包；失败只记日志。
    /// 高频包（移动/攻击）必须这样，否则 recv 链会被 RPC 阻塞。
    /// </summary>
    private void Fire(RpcMethod method, IMessage req, long pid, long sceneKey, long sessionEpoch)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _client.PostAsync(method, req, TimeoutMs,
                    opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()),
                    sceneKey: sceneKey, sessionEpoch: sessionEpoch).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn($"[scene-rpc] {method} 异常 pid={pid}: {ex.Message}");
            }
        });
    }
}
