using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Game.World;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Scene;

public readonly record struct PickupOrder(long PlayerId, int Tid, int Num, string CommandId, bool Retry);
public readonly record struct PickupOutcome(int Code, long InstanceId);

public sealed partial class WorldScene
{
    // null 任务表示出口未接收。任务返回 null 表示入账结果不确定。
    public Func<PickupOrder, Task<PickupOutcome?>> BeginPickup;
    private readonly Dictionary<long, Claim> _pickups = new();
    public int PendingPickupCount => _pickups.Count;

    private sealed class Claim
    {
        public DropEntity Drop;
        public PickupOrder Order;
        public long SessionEpoch;
        public Task<PickupOutcome?> Pending;
        public long RetryAt;
        public int Backoff = 250;
    }

    private void ReservePickup(long pid, long epoch, DropEntity drop)
    {
        if (_pickups.ContainsKey(drop.WorldId))
        {
            _downlink.Send(pid, Msg.ResPickup, new ResPickup { Code = ErrorCode.InvalidState });
            return;
        }
        if (drop.ExpireMs > 0 && drop.ExpireMs <= NowMs)
        {
            RemoveDrop(drop);
            _downlink.Send(pid, Msg.ResPickup, new ResPickup { Code = ErrorCode.NotFound });
            return;
        }
        var id = Guid.NewGuid().ToString("N");
        if (Mmo.Game.Items.ItemConfig.Current.Get(drop.Tid)?.DurablePickup == true) id = "rw-pick-" + id;
        var order = new PickupOrder(pid, drop.Tid, drop.Num, id, false);
        var pending = BeginPickup?.Invoke(order);
        if (pending == null)
        {
            _downlink.Send(pid, Msg.ResPickup, new ResPickup { Code = ErrorCode.RateLimited });
            return;
        }
        _pickups.Add(drop.WorldId, new Claim { Drop = drop, Order = order, SessionEpoch = epoch, Pending = pending });
    }

    // 只由场景帧调用。出口线程不访问实体、AOI 或玩家会话。
    private void ResolvePickups(long nowMs)
    {
        foreach (var claim in _pickups.Values)
        {
            if (claim.Pending == null)
            {
                if (nowMs < claim.RetryAt) continue;
                claim.Pending = BeginPickup?.Invoke(claim.Order with { Retry = true });
            }
            if (claim.Pending is { IsCompleted: false }) continue;
            var result = claim.Pending?.IsCompletedSuccessfully == true ? claim.Pending.Result : null;
            if (result == null || (result.Value.Code == ErrorCode.Ok && result.Value.InstanceId <= 0))
            {
                claim.Pending = null;
                claim.RetryAt = nowMs + claim.Backoff;
                claim.Backoff = Math.Min(10000, claim.Backoff * 2);
                continue;
            }

            var drop = claim.Drop;
            _pickups.Remove(drop.WorldId);
            bool success = result.Value.Code == ErrorCode.Ok;
            if (success || (drop.ExpireMs > 0 && drop.ExpireMs <= nowMs)) RemoveDrop(drop);

            long pid = claim.Order.PlayerId;
            if (_players.TryGetValue(pid, out var player) && player.SessionEpoch == claim.SessionEpoch)
                _downlink.Send(pid, Msg.ResPickup, new ResPickup
                {
                    Code = result.Value.Code, InstanceId = success ? result.Value.InstanceId : 0,
                    Tid = drop.Tid, Num = drop.Num
                });
        }
    }
}
