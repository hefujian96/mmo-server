using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Server.Gateway.Net;
using Mmo.Server.Gateway.Sessions;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Gateway;

public sealed partial class GatewayService
{
    private readonly record struct StopHint(string Host, int Port, long Player, long Epoch);
    private readonly System.Threading.Channels.Channel<StopHint> _stops =
        System.Threading.Channels.Channel.CreateBounded<StopHint>(
            new System.Threading.Channels.BoundedChannelOptions(8192) { SingleReader = true });
    private long _stopSent, _stopFailed;
    public string StopPushStats => $"stopSent={Interlocked.Read(ref _stopSent)} stopFailed={Interlocked.Read(ref _stopFailed)}";

    // 回到会话的单消费者，确保选角或进图 RPC 已结束。关闭回调、超时清理和邮箱收尾可同时到达。
    private void Closed(TcpConnection conn)
    {
        var s = _sessions.GetByConn(conn.Id);
        if (s != null) TryDrain(s);
    }

    private void FinishClosed(Session s)
    {
        if (_sessions.GetByConn(s.Conn.Id) != s || Interlocked.Exchange(ref s.OfflineStarted, 1) != 0) return;
        _sessions.Remove(s);
        if (s.PlayerId <= 0) return;
        if (s.SessionEpoch > 0 && s.SceneHost != null && s.ScenePort > 0 &&
            !_stops.Writer.TryWrite(new StopHint(s.SceneHost, s.ScenePort, s.PlayerId, s.SessionEpoch)))
            Interlocked.Increment(ref _stopFailed);
        _ = NotifyOfflineAsync(s);
    }

    // 提前停推是可失败的提示，绝不能阻塞正式离场、业务屏障或最终落库。
    private async Task StopPushLoopAsync()
    {
        var reader = _stops.Reader;
        var batch = new List<StopHint>(128);
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            while (batch.Count < 128 && reader.TryRead(out var item)) batch.Add(item);
            foreach (var group in batch.GroupBy(x => (x.Host, x.Port)))
            {
                bool ok = false;
                try
                {
                    var req = new GatewayPushBatch { Items = group.Select(x => new GatewayPushItem
                        { PlayerId = x.Player, SessionEpoch = x.Epoch }).ToArray() };
                    var result = await RpcClient.ForEndpoint("scene", group.Key.Host, group.Key.Port)
                        .CallAsync(RpcMethod.SceneStopPush, req, timeoutMs: 500).ConfigureAwait(false);
                    ok = result.Code == 0;
                }
                catch (Exception ex) { Log.Debug($"[gateway] stop push failed: {ex.Message}"); }
                if (ok) Interlocked.Add(ref _stopSent, group.Count());
                else Interlocked.Add(ref _stopFailed, group.Count());
            }
        }
    }
}
