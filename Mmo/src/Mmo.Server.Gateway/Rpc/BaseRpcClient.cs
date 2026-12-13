using System;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;
using Mmo.Shared.Rpc;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Gateway.Rpc;

/// <summary>
/// Base 服务的**远程实现**：把 <see cref="IBaseService"/> / <see cref="IAssetService"/>
/// 的调用翻译成 RPC。
/// <para>
/// 这样网关的业务代码一行都不用改——它仍然对着接口编程，
/// 只是实现从"同进程对象"换成了"跨进程调用"。这就是接口分层带来的收益。
/// </para>
/// </summary>
public sealed class BaseRpcClient : IBaseService, IAssetService
{
    private const int TimeoutMs = 3000;

    private static RpcClient Client => RpcClient.For("base");

    private static string Op(long pid, long acc, string trace)
        => RpcCodec.MakeOpId(pid, acc, string.IsNullOrEmpty(trace) ? Trace.Next() : trace);

    // ================================================================
    //  IBaseService
    // ================================================================

    public async Task<PlayerListResult> GetPlayerListAsync(long accountId)
    {
        var resp = await Client.CallAsync(RpcMethod.PlayerList, new ReqPlayerList(),
            TimeoutMs, idempotent: true, opId: Op(0, accountId, null)).ConfigureAwait(false);

        var r = RpcCodec.Deserialize<ResPlayerList>(resp.Payload);
        return new PlayerListResult
        {
            Code = resp.Code != 0 ? resp.Code : r.Code,
            Players = r.Players,
        };
    }

    public async Task<SelectResult> SelectPlayerAsync(long playerId, long accountId = 0)
    {
        var resp = await Client.CallAsync(RpcMethod.SelectPlayer, new ReqSelectPlayer { PlayerId = playerId },
            TimeoutMs, idempotent: true, opId: Op(playerId, accountId, null)).ConfigureAwait(false);

        var r = RpcCodec.Deserialize<ResSelectPlayer>(resp.Payload);
        return new SelectResult
        {
            SessionEpoch = r.SessionEpoch,
            Code = resp.Code != 0 ? resp.Code : r.Code,
            Player = r.Player,
            Hp = r.Hp,
            MaxHp = r.MaxHp,
            Mp = r.Mp,
            MaxMp = r.MaxMp,
        };
    }

    public async Task<SpatialSnapshot> GetSpatialAsync(long playerId, int preferredMapId, long sessionEpoch = 0)
    {
        var resp = await Client.CallAsync(RpcMethod.GetSpatial, new RpcSpatialReq { MapId = preferredMapId },
            TimeoutMs, idempotent: false, opId: Op(playerId, 0, null), sessionEpoch: sessionEpoch).ConfigureAwait(false);

        if (resp.Code != 0) return null;

        var r = RpcCodec.Deserialize<RpcSpatialResp>(resp.Payload);
        if (r.Code != ErrorCode.Ok) return null;

        return new SpatialSnapshot
        {
            PlayerId = r.PlayerId,
            AccountId = r.AccountId,
            Name = r.Name,
            Level = r.Level,
            Exp = r.Exp,
            Hp = r.Hp,
            MaxHp = r.MaxHp,
            Mp = r.Mp,
            MaxMp = r.MaxMp,
            MapId = r.MapId,
            X = r.X,
            Z = r.Z,
        };
    }

    public void MarkOffline(long playerId, long sessionEpoch = 0)
    {
        // 下线是"尽力而为"，超时也不该阻塞断开流程
        _ = Task.Run(async () =>
        {
            try
            {
                await Client.CallAsync(RpcMethod.Offline, new RpcOfflineReq { PlayerId = playerId },
                    1500, idempotent: true, opId: Op(playerId, 0, null), sessionEpoch: sessionEpoch).ConfigureAwait(false);
            }
            catch (Exception ex) { Log.Warn($"[base-rpc] offline failed: {ex.Message}"); }
        });
    }

    public void SavePosition(long playerId, int mapId, float x, float z, long sessionEpoch)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Client.CallAsync(RpcMethod.SavePosition,
                    new RpcSavePosReq { MapId = mapId, X = x, Z = z },
                    TimeoutMs, idempotent: true, opId: Op(playerId, 0, null), sessionEpoch: sessionEpoch).ConfigureAwait(false);
            }
            catch (Exception ex) { Log.Warn($"[base-rpc] savepos failed: {ex.Message}"); }
        });
    }

    // ================================================================
    //  IAssetService（同步接口 → 阻塞 RPC）
    // ================================================================

    public ResBackpack GetBackpack(long playerId)
    {
        var resp = Call(RpcMethod.Backpack, new ReqPullBackpack(), playerId);
        return RpcCodec.Deserialize<ResBackpack>(resp.Payload);
    }

    public int Equip(long playerId, long instanceId, string traceId)
    {
        var resp = Call(RpcMethod.Equip, new ReqEquip { InstanceId = instanceId }, playerId, traceId);
        return resp.Code != 0 ? resp.Code : RpcCodec.Deserialize<ResEquip>(resp.Payload).Code;
    }

    public int Unequip(long playerId, byte slot, string traceId)
    {
        var resp = Call(RpcMethod.Unequip, new ReqUnequip { Slot = slot }, playerId, traceId);
        return resp.Code != 0 ? resp.Code : RpcCodec.Deserialize<ResUnequip>(resp.Payload).Code;
    }

    public int Destroy(long playerId, long instanceId, int num, string traceId)
    {
        var resp = Call(RpcMethod.DestroyItem, new ReqDestroyItem { InstanceId = instanceId, Num = num }, playerId, traceId);
        return resp.Code != 0 ? resp.Code : RpcCodec.Deserialize<ResDestroyItem>(resp.Payload).Code;
    }

    public int AddItem(long playerId, int tid, int num, string reason, string traceId)
    {
        var resp = Call(RpcMethod.AddItem,
            new RpcAddItemReq { Tid = tid, Num = num, Reason = reason ?? "" }, playerId, traceId);
        return resp.Code != 0 ? resp.Code : RpcCodec.Deserialize<RpcAck>(resp.Payload).Code;
    }

    public int AddCoin(long playerId, long delta, string reason, string traceId)
    {
        var resp = Call(RpcMethod.AddCoin,
            new RpcAddCoinReq { Delta = delta, Reason = reason ?? "" }, playerId, traceId);
        return resp.Code != 0 ? resp.Code : RpcCodec.Deserialize<RpcAck>(resp.Payload).Code;
    }

    public void GetEquipSummary(long playerId, out int attack, out int defense, out int maxHp)
    {
        // 背包快照里不带加成汇总；网关不关心加成，直接把 0 传回（真正需要时再加 RpcMethod.EquipSummary）。
        attack = 0;
        defense = 0;
        maxHp = 0;
    }

    private static RpcEnvelope Call(RpcMethod method, IMessage req, long pid, string trace = null)
    {
        try
        {
            return Client.CallAsync(method, req, TimeoutMs, idempotent: false, opId: Op(pid, 0, trace))
                         .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Error($"[base-rpc] {method} 调用失败", ex);
            return new RpcEnvelope { Code = ErrorCode.SystemErr, Error = ex.Message };
        }
    }
}
