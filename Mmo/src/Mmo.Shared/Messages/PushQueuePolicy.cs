namespace Mmo.Shared.Messages;

/// <summary>
/// 推送队列的水位策略。
/// <para>
/// 场景线程绝不能被发送阻塞，所以"背压"只有一种形式：**到达上限就丢**。
/// 一级队列（场景线程 → flusher）和每个 endpoint 的发送队列都有独立上限；
/// 丢多少必须计数，不能静默。
/// </para>
/// </summary>
public static class PushQueuePolicy
{
    /// <summary>一级队列硬上限（条）。约 200k × 40B ≈ 8MB。</summary>
    public const int MaxQueuedItems = 200_000;

    /// <summary>每个网关 endpoint 的待发批次上限（批）。约 128 × 48KB ≈ 6MB。</summary>
    public const int SenderQueueBatches = 128;

    /// <summary>还能接受吗？空队列总是接受。</summary>
    public static bool CanAccept(long pendingItems) => pendingItems < MaxQueuedItems;
}
