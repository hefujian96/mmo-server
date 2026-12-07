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
/// Scene 服务的**远程实现**。
/// <para>
/// 网关不再持有世界状态：所有空间/战斗操作都转发到场景进程。
/// 场景要发数据包给客户端时，通过 <see cref="GatewayPushServer"/> 反向推回来。
/// </para>
/// </summary>
public sealed class SceneRpcClient : ISceneService
{
    private const int TimeoutMs = 3000;
    private const int EnterTimeoutMs = 6500;   // 比场景侧 5000ms 多 1.5s，避免网关先超时

    private static RpcClient Client => RpcClient.For("scene");

    /// <summary>本网关的回推地址：进场景时告诉场景"这个玩家的推送发回我这里"。</summary>
    private readonly string _pushHost;
    private readonly int _pushPort;

    public SceneRpcClient(string pushHost, int pushPort)
    {
        _pushHost = pushHost;
        _pushPort = pushPort;
    }

    public async Task<EnterSceneResult> EnterSceneAsync(SpatialSnapshot s, string pushHost = null, int pushPort = 0)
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
            var resp = await Client.CallAsync(RpcMethod.EnterScene, req, EnterTimeoutMs,
                idempotent: false, opId: RpcCodec.MakeOpId(s.PlayerId, s.AccountId, Trace.Next()))
                .ConfigureAwait(false);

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
            };
        }
        catch (Exception ex)
        {
            Log.Error("[scene-rpc] EnterScene 失败", ex);
            return new EnterSceneResult { Code = ErrorCode.SystemErr };
        }
    }

    public void LeaveScene(long playerId, LeaveReason reason)
        => Fire(RpcMethod.LeaveScene, new RpcLeaveSceneReq { Reason = (byte)reason }, playerId);

    public void MoveTo(long playerId, float x, float z)
        => Fire(RpcMethod.MoveTo, new RpcMoveReq { X = x, Z = z }, playerId);

    public void Cast(long playerId, int skillId, long targetWorldId)
        => Fire(RpcMethod.CastSkill, new RpcCastReq { SkillId = skillId, TargetWorldId = targetWorldId }, playerId);

    public void Attack(long playerId, long targetWorldId)
        => Fire(RpcMethod.MeleeAttack, new RpcTargetReq { TargetWorldId = targetWorldId }, playerId);

    public void Pickup(long playerId, long dropWorldId)
        => Fire(RpcMethod.PickupDrop, new RpcTargetReq { TargetWorldId = dropWorldId }, playerId);

    // ---- 有序版本 ----
    //
    // 区别只有一个：**在调用方线程上 await 到消息发出去为止**，不再 Task.Run。
    // 调用方（网关会话消费者）按队列顺序逐条 await，就得到了"到达顺序 = 会话队列顺序"。
    // 这不会等待场景的业务处理，只等发送完成（CallAsync 的响应回来时，场景一定已经收下了）。

    public Task MoveToAsync(long playerId, float x, float z, long epoch = 0, long seq = 0)
        => CallOrdered(RpcMethod.MoveTo, new RpcMoveReq { X = x, Z = z }, playerId, epoch, seq);

    public Task CastAsync(long playerId, int skillId, long targetWorldId, long epoch = 0, long seq = 0)
        => CallOrdered(RpcMethod.CastSkill, new RpcCastReq { SkillId = skillId, TargetWorldId = targetWorldId }, playerId, epoch, seq);

    public Task AttackAsync(long playerId, long targetWorldId, long epoch = 0, long seq = 0)
        => CallOrdered(RpcMethod.MeleeAttack, new RpcTargetReq { TargetWorldId = targetWorldId }, playerId, epoch, seq);

    public Task PickupAsync(long playerId, long dropWorldId, long epoch = 0, long seq = 0)
        => CallOrdered(RpcMethod.PickupDrop, new RpcTargetReq { TargetWorldId = dropWorldId }, playerId, epoch, seq);

    private static async Task CallOrdered(RpcMethod method, IMessage req, long pid, long epoch, long seq)
    {
        try
        {
            await Client.CallAsync(method, req, TimeoutMs, idempotent: false,
                opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()),
                actorKey: pid, epoch: epoch, seq: seq).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"[scene-rpc] {method} 有序发送异常 pid={pid}: {ex.Message}");
        }
    }

    public void SetTarget(long playerId, long targetWorldId)
        => Fire(RpcMethod.SetTargetId, new RpcTargetReq { TargetWorldId = targetWorldId }, playerId);

    /// <summary>背压反馈：告诉场景该玩家的下行拥塞等级。</summary>
    public void SetCongestion(long playerId, byte level)
        => Fire(RpcMethod.SetCongestion, new RpcCongestionReq { PlayerId = playerId, Level = level }, playerId);

    /// <summary>存活心跳：场景据此刷新 TTL，防止网关崩溃后留下幽灵。</summary>
    public void Touch(long playerId)
        => Fire(RpcMethod.SceneTouch, new RpcAck(), playerId);

    /// <summary>在线数由场景上报；网关本地不维护（避免两边不一致）。</summary>
    public int OnlinePlayers => -1;

    /// <summary>
    /// 单向通知：不等待结果，失败只记日志。
    /// 高频包（移动/攻击）必须这样，否则 recv 链会被 RPC 阻塞。
    /// </summary>
    private static void Fire(RpcMethod method, IMessage req, long pid)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var resp = await Client.CallAsync(method, req, TimeoutMs,
                    idempotent: false, opId: RpcCodec.MakeOpId(pid, 0, Trace.Next())).ConfigureAwait(false);

                if (resp.Code != 0)
                    Log.Warn($"[scene-rpc] {method} code={resp.Code} {resp.Error} pid={pid}");
            }
            catch (Exception ex)
            {
                Log.Warn($"[scene-rpc] {method} 异常 pid={pid}: {ex.Message}");
            }
        });
    }
}
