using System;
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
        => Fire(RpcMethod.LeaveScene, new RpcLeaveSceneReq { Reason = (byte)reason }, playerId, sceneKey, sessionEpoch);

    public void MoveTo(long playerId, float x, float z, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.MoveTo, new RpcMoveReq { X = x, Z = z }, playerId, sceneKey, sessionEpoch);

    public void Cast(long playerId, int skillId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.CastSkill, new RpcCastReq { SkillId = skillId, TargetWorldId = targetWorldId }, playerId, sceneKey, sessionEpoch);

    public void Attack(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.MeleeAttack, new RpcTargetReq { TargetWorldId = targetWorldId }, playerId, sceneKey, sessionEpoch);

    public void Pickup(long playerId, long dropWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => Fire(RpcMethod.PickupDrop, new RpcTargetReq { TargetWorldId = dropWorldId }, playerId, sceneKey, sessionEpoch);

    // ---- 有序版本（单向）----
    //
    // 在调用方线程上 await 到**整帧写进 socket** 为止，不再等场景回包。
    // 调用方（网关会话消费者）按队列顺序逐条 await，TCP 字节序就是到达顺序，
    // 场景侧再按 playerId 的车道串行 —— 顺序保证不变，但省掉了每个请求一个空 ack。

    public Task MoveToAsync(long playerId, float x, float z, long sceneKey = 0, long sessionEpoch = 0)
        => CallOrdered(RpcMethod.MoveTo, new RpcMoveReq { X = x, Z = z }, playerId, sceneKey, sessionEpoch);

    public Task CastAsync(long playerId, int skillId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => CallOrdered(RpcMethod.CastSkill, new RpcCastReq { SkillId = skillId, TargetWorldId = targetWorldId }, playerId, sceneKey, sessionEpoch);

    public Task AttackAsync(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => CallOrdered(RpcMethod.MeleeAttack, new RpcTargetReq { TargetWorldId = targetWorldId }, playerId, sceneKey, sessionEpoch);

    public Task PickupAsync(long playerId, long dropWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => CallOrdered(RpcMethod.PickupDrop, new RpcTargetReq { TargetWorldId = dropWorldId }, playerId, sceneKey, sessionEpoch);

    private async Task CallOrdered(RpcMethod method, IMessage req, long pid, long sceneKey, long sessionEpoch)
    {
        try
        {
            await _client.PostAsync(method, req, TimeoutMs,
                opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()), sceneKey: sceneKey, sessionEpoch: sessionEpoch).ConfigureAwait(false);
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
