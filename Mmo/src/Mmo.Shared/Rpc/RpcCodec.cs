using System;
using System.IO;
using Mmo.Shared.Protocol;
using ProtoBuf;

namespace Mmo.Shared.Rpc;

/// <summary>
/// RPC 载荷编解码 + 上下文解析。
/// <para>
/// 约定：<c>OpId</c> 形如 <c>pid:123|acc:45|trace:ABC</c>，
/// 目标服务从中取调用者身份（网关负责填，服务端不信任客户端传的 id）。
/// </para>
/// </summary>
public static class RpcCodec
{
    /// <summary>
    /// 序列化复用缓冲。**线程静态**：编码/解码不会嵌套，所以同线程复用安全。
    /// 省掉每个响应一次 MemoryStream 分配（1 万 CCU 时约 4 万次/秒）。
    /// </summary>
    [ThreadStatic] private static MemoryStream _serMs;

    public static byte[] Serialize(IMessage msg)
    {
        if (msg == null) return Array.Empty<byte>();

        var ms = _serMs ??= new MemoryStream(256);
        ms.Position = 0;
        ms.SetLength(0);

        Serializer.Serialize(ms, msg);

        int len = (int)ms.Length;
        if (len == 0) return Array.Empty<byte>();      // 全默认值消息 → 空 payload，不分配

        var buf = new byte[len];
        Buffer.BlockCopy(ms.GetBuffer(), 0, buf, 0, len);
        return buf;
    }

    /// <summary>空载荷 = 全默认值消息，返回默认实例而不是 null。</summary>
    public static T Deserialize<T>(byte[] payload) where T : class, IMessage, new()
    {
        if (payload == null || payload.Length == 0) return new T();
        using var ms = new MemoryStream(payload);
        return Serializer.Deserialize<T>(ms);
    }

    public static long PidOf(string opId) => Field(opId, "pid:");

    public static long AccOf(string opId) => Field(opId, "acc:");

    public static string TraceOf(string opId)
    {
        if (string.IsNullOrEmpty(opId)) return "";
        int i = opId.IndexOf("trace:", StringComparison.Ordinal);
        return i < 0 ? "" : opId.Substring(i + 6);
    }

    /// <summary>构造 OpId。</summary>
    public static string MakeOpId(long pid, long acc, string trace)
        => $"pid:{pid}|acc:{acc}|trace:{trace}";

    private static long Field(string s, string key)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        int i = s.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return 0;

        int start = i + key.Length, end = start;
        while (end < s.Length && char.IsDigit(s[end])) end++;

        return end > start && long.TryParse(s.AsSpan(start, end - start), out long v) ? v : 0;
    }
}
