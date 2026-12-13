using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Mmo.Game.Players;

namespace Mmo.Server.Scene;

public sealed partial class WorldScene
{
    private volatile bool _draining;
    private readonly TaskCompletionSource<bool> _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Queue<PlayerEntity> _finalSaves;
    private volatile string _drainStatus = "等待地图线程";
    public bool Drained => _drained.Task.IsCompleted;
    public string DrainStatus => _drainStatus;

    public Task BeginDrain()
    {
        SealInbox();
        _draining = true;
        return _drained.Task;
    }

    // 地图线程在此阶段只处理回执与最后一批位置。出口满时保留队首，下一帧重试。
    private void DrainFrame()
    {
        if (Drained) return;
        if (!InboxDrained || _pickups.Count > 0 || _experience.Count > 0)
        {
            var ids = _pickups.Values.Select(c => c.Order.CommandId)
                .Concat(_experience.Values.Select(c => c.Order.CommandId)).Take(10);
            _drainStatus = $"inbox={InboxDepth} pickup={_pickups.Count} exp={_experience.Count} orders={string.Join(",", ids)}";
            return;
        }

        _finalSaves ??= new Queue<PlayerEntity>(_players.Values);
        int budget = 256;
        while (budget-- > 0 && _finalSaves.TryPeek(out var player))
        {
            if (OnPlayerLeft?.Invoke(player.PlayerId, _mapId, player.X, player.Z, player.SessionEpoch) == false) break;
            _finalSaves.Dequeue();
        }
        _drainStatus = $"positions={_finalSaves.Count}";
        if (_finalSaves.Count == 0) _drained.TrySetResult(true);
    }
}
