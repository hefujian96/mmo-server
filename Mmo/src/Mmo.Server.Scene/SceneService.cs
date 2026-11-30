using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;

namespace Mmo.Server.Scene;

/// <summary>
/// 场景服务门面。M1 是同进程直调；M4 换成 RPC 后接口不变。
/// 所有世界状态操作都通过 <see cref="SceneActor.Post"/> 投递，绝不直接改。
/// </summary>
public sealed class SceneService : ISceneService
{
    private const int EnterTimeoutMs = 5000;

    private readonly WorldScene _scene;

    public SceneService(WorldScene scene)
    {
        _scene = scene;
    }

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
    {
        _scene.Post(new SceneMessage(SceneMsgKind.PlayerLeave, playerId, reason));
    }

    public void MoveTo(long playerId, float x, float z)
    {
        _scene.Post(new SceneMessage(
            SceneMsgKind.PlayerMove,
            playerId,
            new MovePayload { X = x, Z = z }));
    }

    public int OnlinePlayers => _scene.OnlinePlayers;

    private static async Task<T> WithTimeout<T>(Task<T> task, int timeoutMs, T fallback)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (completed == task)
        {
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
