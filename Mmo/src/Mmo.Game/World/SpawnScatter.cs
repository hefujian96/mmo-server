using System;

namespace Mmo.Game.World;

/// <summary>
/// 出生点散列：把新玩家分散到若干出生区，而不是全部叠在原点。
/// <para>
/// 出生区与 <c>Configs/combat.json</c> 的 spawns 坐标对应；玩家落在区中心 60~120 米外，
/// 既靠近怪物/内容，又不会和刷怪点重合。
/// </para>
/// <para>
/// 动机：1200 人全出生在原点 ±15 米时，每个人的 3×3 AOI 视野里几乎有 1000 个玩家，
/// 位置广播的扇出会达到千万级/秒。
/// </para>
/// </summary>
public static class SpawnScatter
{
    /// <summary>出生区中心（与 combat.json 的 spawns 对应）。</summary>
    public static readonly (float X, float Z)[] Zones =
    {
        (18f, 12f),
        (-22f, 18f),
        (32f, -20f),
        (60f, 40f),
        (-50f, 70f),
        (80f, -60f),
        (-80f, -80f),
        (120f, 110f),
    };

    public const float MinRadius = 60f;
    public const float MaxRadius = 120f;

    public static (float X, float Z) Pick(Random rng)
        => Pick(rng, out _);

    /// <summary>选一个出生区并在环带内随机取点；<paramref name="zoneIndex"/> 便于测试/日志。</summary>
    public static (float X, float Z) Pick(Random rng, out int zoneIndex)
    {
        rng ??= Random.Shared;

        zoneIndex = rng.Next(Zones.Length);
        var zone = Zones[zoneIndex];

        double angle = rng.NextDouble() * Math.PI * 2.0;
        double r = MinRadius + rng.NextDouble() * (MaxRadius - MinRadius);

        return ((float)(zone.X + Math.Cos(angle) * r),
                (float)(zone.Z + Math.Sin(angle) * r));
    }
}
