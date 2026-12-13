using System;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Gateway.Sessions;

/// <summary>仅由会话邮箱的单消费者调用。普通业务串行，场景输入可继续，生命周期等待已受理业务。</summary>
public sealed class BusinessLane
{
    public const int Limit = 8;
    private int _count;
    private volatile Task _tail = Task.CompletedTask;
    public Task Barrier => _tail;
    public int Pending => Volatile.Read(ref _count);

    public bool TryPost(Func<Task> work)
    {
        if (Pending >= Limit) return false;
        Interlocked.Increment(ref _count);
        _tail = RunAsync(_tail, work);
        return true;
    }

    private async Task RunAsync(Task prior, Func<Task> work)
    {
        try
        {
            await prior.ConfigureAwait(false);
            await work().ConfigureAwait(false);
        }
        catch (Exception ex) { Log.Error("[gateway] 业务处理异常", ex); }
        finally { Interlocked.Decrement(ref _count); }
    }

    public static bool IsRealtime(uint msgId) => msgId == Msg.ReqMoveTo || msgId == Msg.ReqCast ||
        msgId == Msg.ReqAttack || msgId == Msg.ReqPickup || msgId == Msg.ReqHeartbeat;
}
