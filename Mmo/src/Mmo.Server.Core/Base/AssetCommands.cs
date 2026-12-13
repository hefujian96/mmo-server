using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Game.Items;
using Mmo.Server.Data;
using Mmo.Shared.Common;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Core.Base;

public sealed partial class AssetService
{
    private readonly SemaphoreSlim _receiptReads = new(2);
    private async Task<AssetReceipt> ReadReceiptAsync(long pid, string id)
    {
        if (!await _receiptReads.WaitAsync(100)) throw new TimeoutException("Receipt lookup busy");
        try { return await _repo.FindCommandAsync(pid, id); }
        finally { _receiptReads.Release(); }
    }

    public async Task<RpcEnvelope> QueryAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        if (pid <= 0 || !AssetMethods.ValidId(env.CommandId)) return new RpcEnvelope { Code = 400 };
        var r = await ReadReceiptAsync(pid, env.CommandId);
        // 未查到也可能正在提交。调用者只能用原命令重试。
        return r == null ? new RpcEnvelope { Code = 404 } : new RpcEnvelope { Payload = RpcCodec.Serialize(r) };
    }

    public async Task<RpcEnvelope> ExecuteAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        if (pid <= 0 || !AssetMethods.ValidId(env.CommandId) || !AssetMethods.IsMutation((RpcMethod)env.Method))
            return new RpcEnvelope { Code = 400, Error = "Missing or invalid asset command" };

        long deadline = Environment.TickCount64 + (env.QueueBudgetMs > 0 ? env.QueueBudgetMs : 3000);
        var original = await GetAsync(pid);
        if (original == null) return new RpcEnvelope { Code = ErrorCode.PlayerNotFound };
        // 仅允许不写物品的命令共享容器。新增命令默认深拷贝。
        var candidate = (RpcMethod)env.Method is RpcMethod.AddCoin or RpcMethod.GainExp or RpcMethod.CommitBid
            ? original.CloneForScalarChange() : original.CloneForAssets();
        var draft = new AssetDraft(candidate, _items);
        var (code, reply) = draft.Execute(env);
        var request = new AssetReceipt
        {
            PlayerId = pid, CommandId = env.CommandId, Method = env.Method,
            RequestHash = SHA256.HashData(env.Payload ?? Array.Empty<byte>()),
            Code = code, Result = RpcCodec.Serialize(reply), Version = checked(original.AssetVersion + 1)
        };

        void Invalidate() => _cache.TryRemove(new KeyValuePair<long, PlayerData>(pid, original));
        int remaining = (int)(deadline - Environment.TickCount64);
        if (remaining <= 0) return new RpcEnvelope { Code = 504, Outcome = AssetOutcome.Rejected, Error = "Expired before submit" };
        AssetReceipt result;
        try
        {
            result = await _data.SubmitAsync(new AssetBatchWire
            {
                Receipt = request,
                TimeoutMs = Math.Max(1, remaining - Math.Min(300, remaining / 4)),
                Ticket = (RpcMethod)env.Method == RpcMethod.RedeemTicket
                    ? RpcCodec.Deserialize<Mmo.Shared.Messages.RpcRedeemTicket>(env.Payload) : null,
                Bid = (RpcMethod)env.Method == RpcMethod.CommitBid
                    ? RpcCodec.Deserialize<Mmo.Shared.Messages.BidSettlement>(env.Payload) : null,
                Purchase = (RpcMethod)env.Method == RpcMethod.ShopPurchase
                    ? RpcCodec.Deserialize<Mmo.Shared.Messages.RpcShopPurchase>(env.Payload) : null,
                Trace = RpcCodec.TraceOf(env.OpId),
                Changes = Array.ConvertAll(draft.Changes, DataWireConvert.ToWire)
            });
        }
        catch (AssetNotAdmittedException busy)
        {
            // 本次请求确定没有进入 Data 事务，不在过载期间清缓存、查单和重载玩家。
            return new RpcEnvelope { Code = busy.Code, Error = busy.Message, CommandId = env.CommandId,
                Outcome = AssetOutcome.Rejected };
        }
        catch (Exception ex)
        {
            Invalidate();
            Interlocked.Increment(ref _urgentFailures);
            Log.Error($"[base] 资产提交未确认 pid={pid} cmd={env.CommandId} {ex.Message}");
            try
            {
                remaining = (int)(deadline - Environment.TickCount64);
                result = remaining > 0 ? await ReadReceiptAsync(pid, env.CommandId)
                    .WaitAsync(TimeSpan.FromMilliseconds(remaining)) : null;
            }
            catch (Exception lookup)
            {
                Log.Warn($"[base] 查单未确认 pid={pid} cmd={env.CommandId} {lookup.Message}");
                result = null;
            }
            if (result == null) return new RpcEnvelope { Code = 503, Error = "Asset outcome unknown",
                CommandId = env.CommandId, Outcome = AssetOutcome.Unknown };
        }

        if (result.PlayerId != pid || result.CommandId != env.CommandId || result.Method != env.Method
            || !request.RequestHash.AsSpan().SequenceEqual(result.RequestHash))
        {
            Invalidate();
            Log.Error($"[base] 资产命令冲突 pid={pid} cmd={env.CommandId} method={env.Method}");
            return new RpcEnvelope { Code = 409, Error = "Asset command conflict" };
        }

        if (result.Replay || result.Version != request.Version) Invalidate();
        else
        {
            if (result.Code != ErrorCode.Ok) candidate = original.CloneForScalarChange();
            candidate.AssetVersion = result.Version;
            _cache.TryUpdate(pid, candidate, original);
        }
        return new RpcEnvelope { Payload = result.Result };
    }
}
