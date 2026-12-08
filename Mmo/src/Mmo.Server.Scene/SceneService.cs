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
    public Action<long, string, int> OnRoute { get; set; }

    public async Task<EnterSceneResult> EnterSceneAsync(SpatialSnapshot snapshot, string pushHost = null, int pushPort = 0, long sceneKey = 0)
    {
        // 先登记回推路由，再进场景 —— 顺序反了的话，
        // 进场景瞬间产生的 AOI 首帧会被发到错误（或默认）的网关。
        if (!string.IsNullOrEmpty(pushHost) && pushPort > 0)
            OnRoute?.Invoke(snapshot.PlayerId, pushHost, pushPort);

        var tcs = new TaskCompletionSource<EnterSceneResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _scene.Post(new SceneMessage(
            SceneMsgKind.PlayerEnter,
            snapshot.PlayerId,
            new EnterPayload { Snapshot = snapshot, Tcs = tcs }));

        var result = await WithTimeout(tcs.Task, EnterTimeoutMs, new EnterSceneResult { Code = ErrorCode.Timeout })
                           .ConfigureAwait(false);

        // 超时后场景可能仍会处理 PlayerEnter（排在队列里），必须补一条 Leave 把它清掉，
        // 否则客户端进图失败但服务端留下幽灵实体。
        if (result.Code == ErrorCode.Timeout)
        {
            OnRoute?.Invoke(snapshot.PlayerId, null, 0);
            _scene.Post(new SceneMessage(SceneMsgKind.PlayerLeave, snapshot.PlayerId, LeaveReason.Timeout));
            Log.Warn($"[scene] enter timeout after {EnterTimeoutMs}ms，已投递清理 player={snapshot.PlayerId}");
        }

        return result;
    }

    public void LeaveScene(long playerId, LeaveReason reason, long sceneKey = 0)
    {
        OnRoute?.Invoke(playerId, null, 0);   // 清除回推路由
        _scene.Post(new SceneMessage(SceneMsgKind.PlayerLeave, playerId, reason));
    }

    public void MoveTo(long playerId, float x, float z, long sceneKey = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.PlayerMove, playerId, new MovePayload { X = x, Z = z }));

    // ---- 战斗 ----

    public void Cast(long playerId, int skillId, long targetWorldId, long sceneKey = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.CastSkill, playerId,
            new CastPayload { SkillId = skillId, TargetWorldId = targetWorldId }));

    public void Attack(long playerId, long targetWorldId, long sceneKey = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.MeleeAttack, playerId,
            new TargetPayload { TargetWorldId = targetWorldId }));

    public void Pickup(long playerId, long dropWorldId, long sceneKey = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.Pickup, playerId,
            new TargetPayload { TargetWorldId = dropWorldId }));

    public void SetTarget(long playerId, long targetWorldId, long sceneKey = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.SetTarget, playerId,
            new TargetPayload { TargetWorldId = targetWorldId }));

    public void Touch(long playerId, long sceneKey = 0)
        => _scene.Post(new SceneMessage(SceneMsgKind.Touch, playerId));

    /// <summary>
    /// 背压回调：由宿主注入，指向 <c>SceneDownlink.SetCongestion</c>。
    /// <para>下行通道线程安全，不需要绕场景线程。</para>
    /// </summary>
    public Action<long, byte> OnCongestion { get; set; }

    public void SetCongestion(long playerId, byte level, long sceneKey = 0) => OnCongestion?.Invoke(playerId, level);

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
