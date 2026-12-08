using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;

namespace Mmo.Server.Global;

/// <summary>
/// 单线程 actor：所有"内存状态"操作都在同一个专用线程上**串行执行**，状态因此不需要加锁。
///
/// <para>
/// 适用范围（很窄，别乱用）：状态是**全服共享**、操作是**纯内存**、QPS 不高的服务，
/// 例如聊天频道、公会/好友、拍卖/邮件。典型收益：删掉一把全局锁 + 顺序天然确定。
/// </para>
///
/// <para>
/// <b>铁律：actor 里不允许做 I/O</b>（DB / Redis / 调别的服务）。
/// 一次 200ms 的 DB 抖动就会让整个 actor 停 200ms，比加锁更糟。
/// I/O 一律通过 <see cref="Post"/> 投到独立的旁路线程（见各服务的 <c>_persist</c>）。
/// </para>
/// </summary>
public sealed class SingleThreadActor : IDisposable
{
    private readonly BlockingCollection<Action> _queue;
    private readonly Thread _thread;
    private readonly string _name;

    public SingleThreadActor(string name, int capacity = 65536)
    {
        _name = name;
        _queue = new BlockingCollection<Action>(capacity);
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = name,
        };
        _thread.Start();
    }

    /// <summary>当前排队深度（诊断用）。</summary>
    public int Depth => _queue.Count;

    /// <summary>投递并等待结果。调用方（RPC handler）应 await 它，不要阻塞线程。</summary>
    public Task<T> RunAsync<T>(Func<T> fn)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            if (!_queue.TryAdd(() =>
            {
                try { tcs.TrySetResult(fn()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }))
            {
                tcs.TrySetException(new InvalidOperationException($"[{_name}] 队列已满"));
            }
        }
        catch (InvalidOperationException)
        {
            tcs.TrySetException(new InvalidOperationException($"[{_name}] 已停止"));
        }

        return tcs.Task;
    }

    public Task RunAsync(Action fn) => RunAsync(() => { fn(); return true; });

    /// <summary>投递不等待（用于持久化等旁路）。异常只记日志，不抛给调用方。</summary>
    public void Post(Action fn)
    {
        try
        {
            if (!_queue.TryAdd(() =>
            {
                try { fn(); }
                catch (Exception ex) { Log.Error($"[{_name}] 旁路任务失败", ex); }
            }))
            {
                Log.Error($"[{_name}] 队列已满，任务被丢弃", null);
            }
        }
        catch (InvalidOperationException) { /* 已停止 */ }
    }

    private void Loop()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            try { action(); }
            catch (Exception ex) { Log.Error($"[{_name}] 执行异常", ex); }
        }
    }

    public void Dispose()
    {
        try { _queue.CompleteAdding(); } catch { }
        try { _thread.Join(3000); } catch { }
        try { _queue.Dispose(); } catch { }
    }
}
