using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Rpc;

namespace Mmo.Server.SceneHost;

/// <summary>
/// 场景 → Base 的有界出口。
/// <para>
/// 以前每个事件一个 <c>Task.Run</c>，战斗高峰会无限占用线程池；
/// 这里改成固定 worker + 有界队列，队列满时丢弃并计数（场景线程绝不阻塞）。
/// </para>
/// </summary>
internal sealed class BaseEgress
{
    private readonly Channel<Func<Task>> _queue;
    private readonly Task[] _workers;

    private long _posted;
    private long _done;
    private long _dropped;
    private long _failed;

    public BaseEgress(int workerCount = 4, int capacity = 8192)
    {
        _queue = Channel.CreateBounded<Func<Task>>(new BoundedChannelOptions(capacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        _workers = new Task[workerCount];
        for (int i = 0; i < workerCount; i++)
            _workers[i] = Task.Run(WorkerAsync);
    }

    /// <summary>非阻塞投递；队列满返回 false（调用方只计数，不重试）。</summary>
    public bool Post(Func<Task> job)
    {
        if (job == null) return false;

        if (_queue.Writer.TryWrite(job))
        {
            Interlocked.Increment(ref _posted);
            return true;
        }

        Interlocked.Increment(ref _dropped);
        return false;
    }

    private async Task WorkerAsync()
    {
        await foreach (var job in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await job().ConfigureAwait(false);
                Interlocked.Increment(ref _done);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _failed);
                Log.Warn($"[egress] base rpc failed: {ex.Message}");
            }
        }
    }

    public string Stats =>
        $"posted={Interlocked.Read(ref _posted)} done={Interlocked.Read(ref _done)} " +
        $"dropped={Interlocked.Read(ref _dropped)} failed={Interlocked.Read(ref _failed)} " +
        $"queue={_queue.Reader.Count}";
}
