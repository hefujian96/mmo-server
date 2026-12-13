using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;

namespace Mmo.Core.Actor;

/// <summary>投递给场景的消息。只放 id 和值，不放活对象引用。</summary>
public readonly struct SceneMessage
{
    public readonly long SessionEpoch;
    public readonly int Kind;
    public readonly long PlayerId;
    public readonly object Payload;

    public SceneMessage(int kind, long playerId, object payload = null, long sessionEpoch = 0)
    {
        SessionEpoch = sessionEpoch;
        Kind = kind;
        PlayerId = playerId;
        Payload = payload;
    }

    public static SceneMessage Of<T>(int kind, long playerId, T payload)
        => new(kind, playerId, payload);
}

/// <summary>
/// 场景 Actor 基类。约定：
/// <list type="number">
/// <item>所有跨线程入口只有 <see cref="Post"/>；</item>
/// <item><see cref="Pump"/> 与 <see cref="Tick"/> 只允许调度线程调用；</item>
/// <item>场景内部状态无需加锁。</item>
/// </list>
/// </summary>
public abstract class SceneActor
{
    /// <summary>
    /// 邮箱上限（条）。约 32k × 32B ≈ 1MB。
    /// <para>
    /// 旧实现是**无界** Channel：登录潮/重连风暴时 RPC 生产速度超过 `Pump` 消费速度（每帧 4096 条），
    /// 队列无上限地涨、延迟无上界。现在满了就丢并计数——宁可丢消息也不能吃光内存。
    /// </para>
    /// </summary>
    public const int InboxCapacity = 32_768;
    public Diagnostics.FrameWindow Performance { get; } = new();

    private readonly Channel<SceneMessage> _inbox =
        Channel.CreateBounded<SceneMessage>(new BoundedChannelOptions(InboxCapacity)
        {
            SingleReader = true,                    // 只有调度线程读
            SingleWriter = false,                   // 多线程可投递
            FullMode = BoundedChannelFullMode.Wait, // 配合 TryWrite：满时返回 false，不阻塞调用方
            AllowSynchronousContinuations = false,  // 避免投递方线程执行回调
        });

    public int Id { get; init; }
    public string Name { get; init; } = "";

    /// <summary>场景累计 Tick 次数（帧号）。</summary>
    public long Frame { get; protected set; }

    /// <summary>是否已被移除（调度器据此跳过）。</summary>
    public volatile bool Closed;

    /// <summary>跨线程唯一入口。返回 false 表示邮箱已满、该消息被丢弃（已计数）。</summary>
    public bool Post(in SceneMessage msg)
    {
        if (_inbox.Writer.TryWrite(msg)) return true;

        long n = Diagnostics.Metrics.InboxDrop();
        if ((n & 1023) == 1)
            Diagnostics.Log.Warn($"[{Name}] 邮箱已满（{InboxCapacity} 条），开始丢弃消息 kind={msg.Kind}，累计 {n}");

        return false;
    }

    /// <summary>邮箱当前积压（诊断用）。</summary>
    protected void SealInbox() => _inbox.Writer.TryComplete();
    protected bool InboxDrained => _inbox.Reader.Completion.IsCompleted;

    public int InboxDepth => _inbox.Reader.CanCount ? _inbox.Reader.Count : -1;

    /// <summary>排干邮箱。只有调度线程调用。</summary>
    internal void Pump()
    {
        // 单帧最多处理 4096 条，避免某个场景把整个 looper 饿死
        int budget = 4096;
        while (budget-- > 0 && _inbox.Reader.TryRead(out var msg))
        {
            try
            {
                Handle(msg);
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Error($"[{Name}] handle message {msg.Kind} failed", ex);
                Diagnostics.Metrics.RecordSceneMessageError(Id);
            }
        }
    }

    /// <summary>推进一帧。只有调度线程调用。</summary>
    public abstract void Tick(long nowMs);

    protected abstract void Handle(in SceneMessage msg);

    /// <summary>场景关闭时的清理。</summary>
    public virtual void OnClosed() { }
}
