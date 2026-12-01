using System;

namespace Mmo.Game.Items;

/// <summary>资产变更类型。只追加，不修改。</summary>
public enum AssetOp : byte
{
    Gain = 1,
    Consume = 2,
    Equip = 3,
    Unequip = 4,
    Destroy = 5,
}

/// <summary>
/// 一条资产流水。对应 M3 的 <c>item_log</c> 表。
/// <para>
/// 作用：任何一件东西都能回答"什么时候、因为什么、从哪来"。
/// 回档、客诉、经济异常排查全靠它。
/// </para>
/// </summary>
public sealed class AssetLogEntry
{
    public string TraceId = "";
    public long PlayerId;
    public AssetOp Op;
    public long InstanceId;
    public int Tid;
    public int DeltaNum;
    public long DeltaCoin;
    public string Reason = "";
    public long CreatedAt;

    public static AssetLogEntry Item(string traceId, long playerId, AssetOp op,
                                     long instanceId, int tid, int deltaNum, string reason)
        => new()
        {
            TraceId = traceId ?? "",
            PlayerId = playerId,
            Op = op,
            InstanceId = instanceId,
            Tid = tid,
            DeltaNum = deltaNum,
            Reason = reason ?? "",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };

    public static AssetLogEntry Coin(string traceId, long playerId, long deltaCoin, string reason)
        => new()
        {
            TraceId = traceId ?? "",
            PlayerId = playerId,
            Op = deltaCoin >= 0 ? AssetOp.Gain : AssetOp.Consume,
            DeltaCoin = deltaCoin,
            Reason = reason ?? "",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
}
