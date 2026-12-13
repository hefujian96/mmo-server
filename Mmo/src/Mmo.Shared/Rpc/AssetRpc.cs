using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Shared.Rpc;

/// <summary>按原命令查询或提交。只有确实没有收据时才允许用同一个键重新投递。</summary>
public static class AssetRpc
{
    /// <summary>同一业务意图最多一次查证重投。第一次 RPC 与查单共享总预算。</summary>
    public static async Task<RpcEnvelope> SubmitWithRetryAsync(this RpcClient client, RpcMethod method,
        IMessage request, string opId, string commandId, int totalMs = 2800)
    {
        if (totalMs <= 0) return new RpcEnvelope { Code = 504, Error = "Asset deadline exceeded", CommandId = commandId, Outcome = AssetOutcome.Rejected };
        long deadline = Environment.TickCount64 + totalMs;
        var result = await client.SubmitAsync(method, request, opId, commandId, false, Math.Min(totalMs, 2000));
        int remaining = (int)(deadline - Environment.TickCount64);
        return result.Code >= 500 && remaining > 0
            ? await client.SubmitAsync(method, request, opId, commandId, true, remaining)
            : result;
    }

    public static async Task<RpcEnvelope> SubmitAsync(this RpcClient client, RpcMethod method, IMessage request,
        string opId, string commandId, bool reconcile, int timeoutMs = 3000)
    {
        if (!AssetMethods.IsMutation(method) || !AssetMethods.ValidId(commandId) || RpcCodec.PidOf(opId) <= 0)
            throw new ArgumentException("Invalid asset command");

        if (reconcile)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            var query = await client.CallAsync(RpcMethod.AssetResult, new RpcAck(), timeoutMs,
                opId: opId, commandId: commandId);
            if (query.Code == 0)
            {
                var r = RpcCodec.Deserialize<AssetReceipt>(query.Payload);
                if (r.PlayerId != RpcCodec.PidOf(opId) || r.CommandId != commandId || r.Method != (int)method ||
                    !SHA256.HashData(RpcCodec.Serialize(request)).AsSpan().SequenceEqual(r.RequestHash))
                    return new RpcEnvelope { Code = 409, Error = "Asset receipt conflict", CommandId = commandId, Outcome = AssetOutcome.Rejected };
                return new RpcEnvelope { Payload = r.Result, CommandId = commandId, Outcome = AssetOutcome.Committed };
            }
            if (query.Code != 404)
            {
                query.CommandId = commandId;
                query.Outcome = AssetOutcome.Unknown;
                return query;
            }
            timeoutMs = (int)Math.Max(0, deadline - Environment.TickCount64);
            if (timeoutMs == 0) return new RpcEnvelope { Code = 504, CommandId = commandId, Outcome = AssetOutcome.Unknown };
        }

        var response = await client.CallAsync(method, request, timeoutMs, opId: opId, commandId: commandId);
        // 本轮重投没能发出，并不能排除上一次已提交。
        if (reconcile && response.Code >= 500) response.Outcome = AssetOutcome.Unknown;
        return response;
    }
}
