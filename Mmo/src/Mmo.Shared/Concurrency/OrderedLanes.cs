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
/// <item>不同 key 分散在固定数量的槽内，不同槽可并行，碰撞时共享 FIFO；</item>
/// <item>空闲车道不占线程：只有队列从空变非空时才起一个消费任务，队列空即退出；</item>
/// <item>一次唤醒连续处理最多 <c>maxBatch</c> 条，摊薄唤醒开销。</item>
/// </list>
/// </para>
///
/// 车道按需分配，固定映射避免回收期间同一 key 出现两条执行链。
/// </summary>
public sealed class OrderedLanes
{
    private sealed class Lane
    {
        public readonly Queue<(Func<Task> Run, int Bytes)> Queue = new(8);
        public bool Running;
        public int Outstanding;
    }

    private readonly ConcurrentDictionary<long, Lane> _lanes = new();

    /// <summary>
    /// key=0 的"无主车道"：给不带 playerId 的请求用（例如场景下行推送批次）。
    /// 它们没有单玩家语义，但**彼此之间仍需保序**——否则批次乱序会让客户端先收到新状态、再收到旧状态。
    /// </summary>
    private readonly Lane _shared = new();

    private readonly int _maxBatch;
    private readonly int _maxLanes;

    private readonly int _perLane, _total, _reserve;
    private readonly long _byteLimit;
    private long _rejected, _bytes;
    private int _outstanding;
    public int Outstanding => Volatile.Read(ref _outstanding);
    public long Rejected => Interlocked.Read(ref _rejected);

    private long _posted;
    private long _executed;
    private long _faulted;
    private long _maxQueue;
    private long _maxItemTicks;

    public OrderedLanes(int maxBatch = 64, int maxLanes = 100_000, int perLane = 4096,
        int total = 16384, int controlReserve = 128, long byteLimit = 64L * 1024 * 1024)
    {
        _perLane = Math.Max(1, perLane);
        _total = Math.Max(1, total);
        _reserve = Math.Max(0, controlReserve);
        _byteLimit = Math.Max(1, byteLimit);
        _maxBatch = Math.Max(1, maxBatch);
        _maxLanes = Math.Max(1, maxLanes);
    }

    /// <summary>
    /// 投递一个工作项。超限时拒绝新工作，控制消息可使用额外容量，仍按 FIFO 执行。
    /// <para>同一 key 的工作项严格按 Post 顺序执行，前一个 await 完成后才执行下一个。</para>
    /// </summary>
    public bool Post(long key, Func<Task> job, int bytes = 0, bool control = false)
    {
        if (job == null || bytes < 0) return false;

        Lane lane;
        if (key == 0)
        {
            lane = _shared;
        }
        else
        {
            // 先混合高低位，避免分区 ID 或自增步长与槽数有公因数时出现热点。
            ulong hash = unchecked((ulong)key * 11400714819323198485UL);
            long slot = (long)((hash ^ (hash >> 32)) % (uint)_maxLanes);
            lane = _lanes.GetOrAdd(slot, static _ => new Lane());
        }

        bool start;
        int depth;
        lock (lane)
        {
            int reserve = control ? _reserve : 0;
            int total = Interlocked.Increment(ref _outstanding);
            long pending = Interlocked.Add(ref _bytes, bytes);
            if (lane.Outstanding >= _perLane + reserve || total > _total + reserve ||
                pending > _byteLimit + reserve * 1024L)
            {
                Interlocked.Decrement(ref _outstanding);
                Interlocked.Add(ref _bytes, -bytes);
                Interlocked.Increment(ref _rejected);
                return false;
            }
            lane.Outstanding++;
            lane.Queue.Enqueue((job, bytes));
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
                (Func<Task> Run, int Bytes) job;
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
                    await job.Run().ConfigureAwait(false);
                    Interlocked.Increment(ref _executed);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _faulted);
                    RpcLog.Error("[lane] 有序车道执行失败", ex);
                }
                finally
                {
                    lock (lane) lane.Outstanding--;
                    Interlocked.Decrement(ref _outstanding);
                    Interlocked.Add(ref _bytes, -job.Bytes);
                    long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    if (dt > Interlocked.Read(ref _maxItemTicks)) Interlocked.Exchange(ref _maxItemTicks, dt);
                }
            }

            // 热车道让出一次，避免同线程立刻抢回、把别的车道饿死
            await Task.Yield();
        }
    }

    /// <summary>诊断：车道数 / 投递 / 执行 / 失败 / 最大队列 / 单项最大耗时。</summary>
    public string Stats
    {
        get
        {
            double f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            return $"lanes={_lanes.Count} outstanding={Outstanding} queuedBytes={Interlocked.Read(ref _bytes)} rejected={Rejected} posted={Interlocked.Read(ref _posted)} " +
                   $"exec={Interlocked.Read(ref _executed)} err={Interlocked.Read(ref _faulted)} " +
                   $"maxQ={Interlocked.Read(ref _maxQueue)} " +
                   $"maxItemMs={(f <= 0 ? 0 : Interlocked.Read(ref _maxItemTicks) / f):F1}";
        }
    }
}
