using System.Diagnostics;

namespace Mmo.Shared.Messages;

/// <summary>仅同机隔离压测启用。以同一系统单调时钟取毫秒，禁止跨机减时间戳。</summary>
public static class DownlinkProbe
{
    public const byte Flag = 0x80;
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("MMO_LOCAL_PUSH_PROBE") == "1"
        && Environment.GetEnvironmentVariable("MMO_SELFTEST_REDIS") == "127.0.0.1:14878"
        && Environment.GetEnvironmentVariable("MMO_ADVERTISE_HOST") == "127.0.0.1";

    public static ushort Now => unchecked((ushort)(Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000)));
    // 加一让零始终表示未启用。两个 16 位计时字段使用模减，量程为 65.536 秒。
    public static int Stamp() => Enabled ? Now + 1 : 0;
    public static int Elapsed(ushort start, ushort end) => unchecked((ushort)(end - start));
}
