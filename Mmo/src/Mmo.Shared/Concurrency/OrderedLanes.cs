using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Shared.Rpc;

namespace Mmo.Shared.Concurrency;

/// <summary>
/// 按 key（通常是 playerId）**串行执行**的有序车道。
///
/// <para>
/// 解决的问题：同一玩家的消息如果被并发处理（每个请求一个 <c>Task.Run</c>），
/// 执行顺序就由线程池调度决定，而不是由到达顺序决定。
/// 典型后果："移动 → 施法" 被反过来执行，施法用**旧位置**做距离校验，误判"超出距离"。
/// </para>
///
/// <para>
/// 语义（这就是 C-lite 里的 Actor 信箱）：
/// <list type="bullet">
/// <item>同一个 key：严格 FIFO，**永不并发**；</item>
/// <item>不同 key：并行，互不阻塞；</item>
/// <item>空闲车道不占线程：只有队列从空变非空时才起一个消费任务，队列空即退出；</item>
/// <item>一次唤醒连续处理最多 <c>maxBatch</c> 条，摊薄唤醒开销。</item>
/// </list>
/// </para>
///
/// <para>
/// 性能：线程数不随玩家数增长。稳态开销 = 每消息几十纳秒入队 + 一次跨线程唤醒（按批摊销），
/// 相对场景 50ms 的帧周期可以忽略。
/// </para>
///
/// <para>
/// 注意：车道对象**永不回收**（回收会与并发 Post 竞争，可能产生同一 key 两条消费链 → 破坏顺序）。
/// 每个玩家约 100B，单进程几万玩家也只有几 MB。
/// </para>
/// </summary>
public sealed class OrderedLanes
{
    private sealed class Lane
    {
        public readonly Queue<Func<Task>> Queue = new(8);
        public bool Running;
    }

    private readonly ConcurrentDictionary<long, Lane> _lanes = new();

    /// <summary>
    /// key=0 的"无主车道"：给不带 playerId 的请求用（例如场景下行推送批次）。
    /// 它们没有单玩家语义，但**彼此之间仍需保序**——否则批次乱序会让客户端先收到新状态、再收到旧状态。
    /// </summary>
    private readonly Lane _shared = new();

    private readonly int _maxBatch;
    private readonly int _maxLanes;

    private long _posted;
    private long _executed;
    private long _faulted;
    private long _rejected;
    private long _maxQueue;
    private long _maxItemTicks;

    public OrderedLanes(int maxBatch = 64, int maxLanes = 100_000)
    {
        _maxBatch = Math.Max(1, maxBatch);
        _maxLanes = Math.Max(1, maxLanes);
    }

    /// <summary>
    /// 投递一个工作项，返回 false 表示被拒绝（车道数超上限），调用方需自行降级。
    /// <para>同一 key 的工作项严格按 Post 顺序执行，前一个 await 完成后才执行下一个。</para>
    /// </summary>
    public bool Post(long key, Func<Task> job)
    {
        if (job == null) return false;

        Lane lane;
        if (key == 0)
        {
            lane = _shared;
        }
        else
        {
            if (_lanes.Count >= _maxLanes && !_lanes.ContainsKey(key))
            {
                Interlocked.Increment(ref _rejected);
                return false;
            }

            lane = _lanes.GetOrAdd(key, static _ => new Lane());
        }

        bool start;
        int depth;
        lock (lane)
        {
            lane.Queue.Enqueue(job);
            depth = lane.Queue.Count;
            start = !lane.Running;
            if (start) lane.Running = true;
        }

        Interlocked.Increment(ref _posted);
        if (depth > Interlocked.Read(ref _maxQueue)) Interlocked.Exchange(ref _maxQueue, depth);

        if (start) _ = Task.Run(() => DrainAsync(lane));
        return true;
    }

    private async Task DrainAsync(Lane lane)
    {
        while (true)
        {
            for (int i = 0; i < _maxBatch; i++)
            {
                Func<Task> job;
                lock (lane)
                {
                    if (lane.Queue.Count == 0)
                    {
                        // 先清标志再返回：此后的 Post 会自己起消费者，不会丢消息
                        lane.Running = false;
                        return;
                    }

                    job = lane.Queue.Dequeue();
                }

                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    await job().ConfigureAwait(false);
                    Interlocked.Increment(ref _executed);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _faulted);
                    RpcLog.Error("[lane] 有序车道执行失败", ex);
                }
                finally
                {
                    long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    if (dt > Interlocked.Read(ref _maxItemTicks)) Interlocked.Exchange(ref _maxItemTicks, dt);
                }
            }

            // 热车道让出一次，避免同线程立刻抢回、把别的车道饿死
            await Task.Yield();
        }
    }

    /// <summary>诊断：车道数 / 投递 / 执行 / 失败 / 拒绝 / 最大队列 / 单项最大耗时。</summary>
    public string Stats
    {
        get
        {
            double f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            return $"lanes={_lanes.Count} posted={Interlocked.Read(ref _posted)} " +
                   $"exec={Interlocked.Read(ref _executed)} err={Interlocked.Read(ref _faulted)} " +
                   $"rejected={Interlocked.Read(ref _rejected)} maxQ={Interlocked.Read(ref _maxQueue)} " +
                   $"maxItemMs={(f <= 0 ? 0 : Interlocked.Read(ref _maxItemTicks) / f):F1}";
        }
    }
}
