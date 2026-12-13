using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Scene;

public sealed partial class SceneDownlink
{
    // 丢失不可重放事件后要求当前会话重连并重新拉取。控制路径与满的发送队列分开。
    private readonly System.Threading.Channels.Channel<(long Player, RouteInfo Route)> _recoveries =
        System.Threading.Channels.Channel.CreateBounded<(long, RouteInfo)>(
            new System.Threading.Channels.BoundedChannelOptions(8192) { SingleReader = true });
    private Task _recoveryTask;
    private long _recoverySent, _recoveryFailed, _recoveryStale;

    private void RecoverEncodeFailure(long player, uint msg)
    {
        if (Msg.IsDiscardableDownlink(msg)) return;
        Interlocked.Increment(ref _criticalDropped);
        if (_routes.TryGetValue(player, out var r)) RequestRecovery(player, r.SessionEpoch);
        else Interlocked.Increment(ref _recoveryStale);
    }

    private void RequestRecovery(long player, long epoch)
    {
        if (epoch <= 0 || !_routes.TryGetValue(player, out var route) || route.SessionEpoch != epoch)
        {
            Interlocked.Increment(ref _recoveryStale);
            return;
        }
        if (Interlocked.Exchange(ref route.RecoveryPending, 1) != 0) return;
        if (_recoveries.Writer.TryWrite((player, route))) return;
        Interlocked.Increment(ref _recoveryFailed);
        Volatile.Write(ref route.RecoveryPending, 0);
    }

    private async Task RecoverAsync()
    {
        var reader = _recoveries.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            var group = new List<(long Player, RouteInfo Route)>(128);
            while (group.Count < 128 && reader.TryRead(out var entry))
            {
                if (_routes.TryGetValue(entry.Player, out var route) && ReferenceEquals(route, entry.Route))
                    group.Add(entry);
                else Interlocked.Increment(ref _recoveryStale);
            }
            foreach (var endpoint in group.GroupBy(x => x.Route.Key))
            {
                var r = endpoint.First().Route;
                var batch = new GatewayPushBatch
                {
                    Items = endpoint.Select(x => new GatewayPushItem
                        { PlayerId = x.Player, SessionEpoch = x.Route.SessionEpoch }).ToArray()
                };
                bool sent = false;
                try
                {
                    var response = await RpcClient.ForEndpoint("gatewayrpc", r.Host, r.Port)
                        .CallAsync(RpcMethod.GatewayResync, batch, timeoutMs: 1000).ConfigureAwait(false);
                    sent = response.Code == 0;
                }
                catch (Exception) { /* 失败在下方统一结算。禁止重放原推送。 */ }
                if (sent) Interlocked.Add(ref _recoverySent, batch.Items.Length);
                else
                {
                    Interlocked.Add(ref _recoveryFailed, batch.Items.Length);
                    foreach (var x in endpoint) Volatile.Write(ref x.Route.RecoveryPending, 0);
                }
            }
        }
    }
}
