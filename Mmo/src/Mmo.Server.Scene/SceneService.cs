using System;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;

namespace Mmo.Server.Scene;

/// <summary>
/// 场景服务门面。M2 仍是同进程直调；M4 换成 RPC 后接口不变。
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

    public Task<EnterSceneResult> EnterSceneAsync(SpatialSnapshot snapshot)
    {
        var tcs = new TaskCompletionSource<EnterSceneResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _scene.Post(new SceneMessage(
            SceneMsgKind.PlayerEnter,
            snapshot.PlayerId,
            new EnterPayload { Snapshot = snapshot, Tcs = tcs }));

        return WithTimeout(tcs.Task, EnterTimeoutMs, new EnterSceneResult { Code = ErrorCode.Timeout });
    }

    public void LeaveScene(long playerId, LeaveReason reason)
        => _scene.Post(new SceneMessage(SceneMsgKind.PlayerLeave, playerId, reason));

    public void MoveTo(long playerId, float x, float z)
        => _scene.Post(new SceneMessage(SceneMsgKind.PlayerMove, playerId, new MovePayload { X = x, Z = z }));

    // ---- M2：战斗 ----

    public void Cast(long playerId, int skillId, long targetWorldId)
        => _scene.Post(new SceneMessage(SceneMsgKind.CastSkill, playerId,
            new CastPayload { SkillId = skillId, TargetWorldId = targetWorldId }));

    public void Attack(long playerId, long targetWorldId)
        => _scene.Post(new SceneMessage(SceneMsgKind.MeleeAttack, playerId,
            new TargetPayload { TargetWorldId = targetWorldId }));

    public void Pickup(long playerId, long dropWorldId)
        => _scene.Post(new SceneMessage(SceneMsgKind.Pickup, playerId,
            new TargetPayload { TargetWorldId = dropWorldId }));

    public void SetTarget(long playerId, long targetWorldId)
        => _scene.Post(new SceneMessage(SceneMsgKind.SetTarget, playerId,
            new TargetPayload { TargetWorldId = targetWorldId }));

    /// <summary>
    /// 背压回调（M5-17）：由宿主注入，指向 <c>SceneDownlink.SetCongestion</c>。
    /// <para>下行通道线程安全，不需要绕场景线程。</para>
    /// </summary>
    public Action<long, byte> OnCongestion { get; set; }

    public void SetCongestion(long playerId, byte level) => OnCongestion?.Invoke(playerId, level);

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
