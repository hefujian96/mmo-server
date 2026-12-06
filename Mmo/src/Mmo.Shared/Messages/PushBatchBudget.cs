namespace Mmo.Shared.Messages;

/// <summary>
/// 推送批次预算：按**线上字节**切批，而不是只按条数。
/// <para>
/// 单次 RPC 的请求体最终要过一个 64KB 的帧（<c>FrameHeader.MaxFrameLength</c>），
/// 而 RpcClient 的序列化缓冲也是 64KB。只按 2000 条切批时，
/// 2000 × 40B ≈ 80KB 就会在序列化时溢出，变成空 payload 被静默丢弃。
/// </para>
/// <para>
/// 这里取 48KB 作为批次预算，给 RpcEnvelope 字段、protobuf tag 和后续扩展留余量。
/// </para>
/// </summary>
public static class PushBatchBudget
{
    /// <summary>单批 payload 预算（字节）。</summary>
    /// <remarks>
    /// 48KB → 56KB：RpcEnvelope 单请求硬上限是 60KB，56KB 留 4KB 给信封字段与 protobuf tag。
    /// </remarks>
    public const int MaxBatchBytes = 56 * 1024;

    /// <summary>单条 item 的固定开销估算：PlayerId/MsgId/Body 的 tag + length。</summary>
    public const int PerItemOverhead = 32;

    /// <summary>一条推送在批次里占用的估算字节数。</summary>
    public static int ItemBytes(int bodyLength)
        => (bodyLength < 0 ? 0 : bodyLength) + PerItemOverhead;

    /// <summary>
    /// 当前批次还能不能放下这一条。
    /// <para>空批次永远接受第一条：单条超过预算时由上层单独成批并报错，避免死循环。</para>
    /// </summary>
    public static bool CanAppend(int currentBytes, int bodyLength)
        => currentBytes <= 0 || currentBytes + ItemBytes(bodyLength) <= MaxBatchBytes;
}
