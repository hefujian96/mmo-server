using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Shared.Rpc;

namespace Mmo.Shared.Concurrency;

/// <summary>
/// C-lite 的 Actor 运行时：按 key 串行执行 + 会话围栏（Epoch）+ 序号校验（Seq）。
///
/// <para>
/// 与 <see cref="OrderedLanes"/> 的区别：
/// <list type="bullet">
/// <item>带 <b>Epoch 围栏</b>：玩家重连后，旧会话在途的消息（epoch 更小）直接丢弃，
///       不会去操作已经被新会话接管的实体；</item>
/// <item>带 <b>Seq 校验</b>：同一 actor 的序号必须严格递增，重复/回退的消息丢弃，
///       出现缺口（丢消息）会计数——顺序问题从"靠猜"变成可观测；</item>
/// <item>提供 <b>RunAsync</b>：服务内部可以把工作投给另一个 actor（例如 chat 投给频道 actor）
///       并等待它执行完，用于"跨实体但单向"的定序；</item>
/// <item>key 不再限定 playerId：队伍/交易会话/聊天频道都可以用同一个运行时。</item>
/// </list>
/// </para>
///
/// <para>
/// 铁律（C-lite 的边界）：<b>两个 actor 之间不允许互相 await</b>。
/// RunAsync 只能"单向投递 + 等待结果"，不能出现 A 等 B、B 等 A。
/// 跨玩家业务（交易/组队）要提升为独立的会话 actor（TradeActor/TeamActor）来裁决。
/// </para>
/// </summary>
public sealed class ActorRuntime
{
    /// <summary>投递结果。</summary>
    public enum PostResult
    {
        /// <summary>已入队，会按顺序执行。</summary>
        Accepted = 0,
        /// <summary>epoch 比该 actor 当前已知的小 —— 来自已被取代的旧会话。</summary>
        StaleEpoch = 1,
        /// <summary>seq 不大于已执行的 seq —— 重复或回退。</summary>
        DuplicateSeq = 2,
        /// <summary>actor 数超过上限，拒绝。</summary>
        Rejected = 3,
    }

    private sealed class Actor
    {
        public readonly Queue<Func<Task>> Queue = new(8);
        public bool Running;

        /// <summary>该 actor 见过的最大 epoch（围栏）。</summary>
        public long Epoch;

        /// <summary>已执行的最大 seq。</summary>
        public long LastSeq;

        public long Executed;
        public long LastActiveTicks;
    }

    private readonly ConcurrentDictionary<long, Actor> _actors = new();

    /// <summary>key=0 的共享 actor：没有实体归属的请求（如下行批次）也要保序。</summary>
    private readonly Actor _shared = new();

    private readonly int _maxBatch;
    private readonly int _maxActors;

    private long _posted, _executed, _faulted, _rejected, _stale, _dupSeq, _gaps;
    private long _maxQueue, _maxItemTicks;

    public ActorRuntime(int maxBatch = 64, int maxActors = 100_000)
    {
        _maxBatch = Math.Max(1, maxBatch);
        _maxActors = Math.Max(1, maxActors);
    }

    /// <summary>
    /// 投递一个工作项。
    /// <para><paramref name="epoch"/> 与 <paramref name="seq"/> 传 0 表示"不校验"（兼容旧调用）。</para>
    /// </summary>
    public PostResult Post(long key, long epoch, long seq, Func<Task> job)
    {
        if (job == null) return PostResult.Rejected;

        Actor actor;
        if (key == 0)
        {
            actor = _shared;
        }
        else
        {
            if (_actors.Count >= _maxActors && !_actors.ContainsKey(key))
            {
                Interlocked.Increment(ref _rejected);
                return PostResult.Rejected;
            }

            actor = _actors.GetOrAdd(key, static _ => new Actor());
        }

        bool start;
        int depth;

        lock (actor)
        {
            // ① 围栏：来自旧会话的消息直接丢
            if (epoch != 0 && actor.Epoch != 0 && epoch < actor.Epoch)
            {
                Interlocked.Increment(ref _stale);
                return PostResult.StaleEpoch;
            }
            if (epoch > actor.Epoch) actor.Epoch = epoch;

            // ② 序号：必须严格递增
            if (seq != 0)
            {
                if (seq <= actor.LastSeq)
                {
                    Interlocked.Increment(ref _dupSeq);
                    return PostResult.DuplicateSeq;
                }
                if (seq > actor.LastSeq + 1) Interlocked.Increment(ref _gaps);
                actor.LastSeq = seq;
            }

            actor.Queue.Enqueue(job);
            actor.LastActiveTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            depth = actor.Queue.Count;
            start = !actor.Running;
            if (start) actor.Running = true;
        }

        Interlocked.Increment(ref _posted);
        if (depth > Interlocked.Read(ref _maxQueue)) Interlocked.Exchange(ref _maxQueue, depth);

        if (start) _ = Task.Run(() => DrainAsync(actor));
        return PostResult.Accepted;
    }

    /// <summary>
    /// 投递给某个 actor 并等待它执行完（单向，不形成 actor 之间的等待环）。
    /// 用于服务内部的"跨实体定序"，例如 chat 把发言投给频道 actor。
    /// </summary>
    public async Task<bool> RunAsync(long key, long epoch, Func<Task> job)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var r = Post(key, epoch, 0, async () =>
        {
            try
            {
                await job().ConfigureAwait(false);
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
                throw;
            }
        });

        if (r != PostResult.Accepted)
        {
            tcs.TrySetResult(false);
            return false;
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task DrainAsync(Actor actor)
    {
        while (true)
        {
            for (int i = 0; i < _maxBatch; i++)
            {
                Func<Task> job;
                lock (actor)
                {
                    if (actor.Queue.Count == 0)
                    {
                        actor.Running = false;
                        return;
                    }

                    job = actor.Queue.Dequeue();
                }

                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    await job().ConfigureAwait(false);
                    Interlocked.Increment(ref _executed);
                    actor.Executed++;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _faulted);
                    RpcLog.Error("[actor] 执行失败", ex);
                }
                finally
                {
                    long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    if (dt > Interlocked.Read(ref _maxItemTicks)) Interlocked.Exchange(ref _maxItemTicks, dt);
                }
            }

            await Task.Yield();
        }
    }

    public string Stats
    {
        get
        {
            double f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            return $"actors={_actors.Count} posted={Interlocked.Read(ref _posted)} " +
                   $"exec={Interlocked.Read(ref _executed)} err={Interlocked.Read(ref _faulted)} " +
                   $"stale={Interlocked.Read(ref _stale)} dupSeq={Interlocked.Read(ref _dupSeq)} " +
                   $"gaps={Interlocked.Read(ref _gaps)} rejected={Interlocked.Read(ref _rejected)} " +
                   $"maxQ={Interlocked.Read(ref _maxQueue)} maxItemMs={(f <= 0 ? 0 : Interlocked.Read(ref _maxItemTicks) / f):F1}";
        }
    }
}
