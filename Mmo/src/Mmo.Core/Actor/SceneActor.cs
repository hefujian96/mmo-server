using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;

namespace Mmo.Core.Actor;

/// <summary>投递给场景的消息。只放 id 和值，不放活对象引用。</summary>
public readonly struct SceneMessage
{
    public readonly int Kind;
    public readonly long PlayerId;
    public readonly object Payload;

    public SceneMessage(int kind, long playerId, object payload = null)
    {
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
    private readonly Channel<SceneMessage> _inbox =
        Channel.CreateUnbounded<SceneMessage>(new UnboundedChannelOptions
        {
            SingleReader = true,                    // 只有调度线程读
            SingleWriter = false,                   // 多线程可投递
            AllowSynchronousContinuations = false,  // 避免投递方线程执行回调
        });

    public int Id { get; init; }
    public string Name { get; init; } = "";

    /// <summary>场景累计 Tick 次数（帧号）。</summary>
    public long Frame { get; protected set; }

    /// <summary>是否已被移除（调度器据此跳过）。</summary>
    public volatile bool Closed;

    /// <summary>跨线程唯一入口。</summary>
    public void Post(in SceneMessage msg) => _inbox.Writer.TryWrite(msg);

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
