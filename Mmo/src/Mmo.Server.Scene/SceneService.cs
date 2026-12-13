using System;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;

namespace Mmo.Server.Scene;

/// <summary>
/// 场景服务门面。进程内直调与网关侧的 RPC 实现共用同一接口。
/// <para>
/// 所有世界状态操作都通过 <see cref="SceneActor.Post"/> 投递，绝不直接改。
/// </para>
/// </summary>
public sealed class SceneService : ISceneService
{
    private const int EnterTimeoutMs = 5000;

    private readonly WorldScene _scene;

    public SceneService(WorldScene scene) => _scene = scene;

    public WorldScene Scene => _scene;

    /// <summary>
    /// 注册"该玩家的推送该发回哪台网关"。由宿主注入，指向 <c>SceneDownlink.SetRoute</c>。
    /// <para>port ≤ 0 表示清除路由。</para>
    /// </summary>
    public Action<long, string, int, long> OnRoute { get; set; }

    public async Task<EnterSceneResult> EnterSceneAsync(SpatialSnapshot snapshot, string pushHost = null, int pushPort = 0, long sceneKey = 0, long sessionEpoch = 0)
    {
        if (snapshot == null || snapshot.PlayerId <= 0)
            return new EnterSceneResult { Code = ErrorCode.InvalidParam };

        var tcs = new TaskCompletionSource<EnterSceneResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // 路由在地图线程校验通过后、首帧推送前绑定。入队失败不会覆盖原路由。
        var enter = new EnterPayload { Snapshot = snapshot, Tcs = tcs };
        if (!string.IsNullOrEmpty(pushHost) && pushPort > 0)
            enter.BindRoute = () => OnRoute?.Invoke(snapshot.PlayerId, pushHost, pushPort, sessionEpoch);
        if (!_scene.Post(new SceneMessage(SceneMsgKind.PlayerEnter, snapshot.PlayerId, enter, sessionEpoch)))
            return new EnterSceneResult { Code = ErrorCode.SystemErr };

        var result = await WithTimeout(tcs.Task, EnterTimeoutMs, new EnterSceneResult { Code = ErrorCode.Timeout })
                           .ConfigureAwait(false);
        // 只取消这次入场，避免迟到的 Leave 误删重连后的实体。
        if (result.Code == ErrorCode.Timeout && !tcs.TrySetResult(result))
            return await tcs.Task.ConfigureAwait(false);

        return result;
    }

    public void LeaveScene(long playerId, LeaveReason reason, long sceneKey = 0, long sessionEpoch = 0)
        => TryLeaveScene(playerId, reason, sessionEpoch);

    public bool TryLeaveScene(long playerId, LeaveReason reason, long sessionEpoch)
        => _scene.Post(new SceneMessage(SceneMsgKind.PlayerLeave, playerId, reason, sessionEpoch));

    public void MoveTo(long playerId, float x, float z, long sceneKey = 0, long sessionEpoch = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.PlayerMove, playerId, new MovePayload { X = x, Z = z }, sessionEpoch));

    // ---- 战斗 ----

    public void Cast(long playerId, int skillId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => TryCast(playerId, skillId, targetWorldId, sceneKey, sessionEpoch);

    public bool TryCast(long playerId, int skillId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.CastSkill, playerId,
            new CastPayload { SkillId = skillId, TargetWorldId = targetWorldId }, sessionEpoch));

    public void Attack(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.MeleeAttack, playerId,
            new TargetPayload { TargetWorldId = targetWorldId }, sessionEpoch));

    public void Pickup(long playerId, long dropWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => TryPickup(playerId, dropWorldId, sceneKey, sessionEpoch);

    public bool TryPickup(long playerId, long dropWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.Pickup, playerId,
            new TargetPayload { TargetWorldId = dropWorldId }, sessionEpoch));

    public void SetTarget(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.SetTarget, playerId,
            new TargetPayload { TargetWorldId = targetWorldId }, sessionEpoch));

    public void Touch(long playerId, long sceneKey = 0, long sessionEpoch = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.Touch, playerId, sessionEpoch: sessionEpoch));

    public void SetCongestion(long playerId, byte level, long sceneKey = 0, long sessionEpoch = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.Congestion, playerId, level, sessionEpoch));

    public int OnlinePlayers => _scene.OnlinePlayers;

    private static async Task<T> WithTimeout<T>(Task<T> task, int timeoutMs, T fallback)
    {
        // 用可取消的定时器，避免每次进场景都留下一个 5 秒的空定时器
        using var cts = new System.Threading.CancellationTokenSource(timeoutMs);
        var delay = Task.Delay(System.Threading.Timeout.Infinite, cts.Token);

        var completed = await Task.WhenAny(task, delay).ConfigureAwait(false);
        if (completed == task)
        {
            cts.Cancel();
            try { return await task.ConfigureAwait(false); }
            catch (Exception ex)
            {
                Log.Error("[scene] enter scene threw", ex);
                return fallback;
            }
        }

        Log.Warn($"[scene] enter scene timeout after {timeoutMs}ms");
        return fallback;
    }
}
