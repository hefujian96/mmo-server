using System;
using System.Threading;

namespace Mmo.Shared.Common;

/// <summary>
/// 请求追踪 id。
/// <para>
/// 一次请求生成一个，贯穿 Gateway → Scene → Base → DataService。
/// 拆进程之后靠它把 3 个进程的日志串起来（M4 的硬性要求）。
/// </para>
/// </summary>
public static class Trace
{
    private static long _seq;

    public static string Next()
        => $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds():X}{Interlocked.Increment(ref _seq):X4}";
}
