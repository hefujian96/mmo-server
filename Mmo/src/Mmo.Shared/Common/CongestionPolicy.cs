namespace Mmo.Shared.Common;

/// <summary>
/// 下行拥塞降频策略：
/// level 1 = 每 2 个可丢包发 1 个（50%），level 2 = 每 4 个发 1 个（25%）。
/// </summary>
public static class CongestionPolicy
{
    public static bool ShouldSend(int level, ref int tick)
    {
        int n = ++tick;
        int mask = level >= 2 ? 3 : 1;
        return (n & mask) == 0;
    }
}
