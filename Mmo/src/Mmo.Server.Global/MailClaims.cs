using System;
using System.Linq;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

public sealed partial class TradeService
{
    private Task<IMessage> MailClaimAsync(long pid, ReqMailClaim req)
        => req.MailId <= 0 ? Task.FromResult<IMessage>(new ResMail { Code = ErrorCode.InvalidParam })
            : ClaimAsync(pid, req.OrderId, req.MailId);

    private Task<IMessage> MailClaimAllAsync(long pid, ReqMailClaimAll req)
        => ClaimAsync(pid, req.OrderId, 0);

    private (int Code, Mail[] Mails) SelectClaims(long pid, long mailId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (mailId == 0)
            return (0, _mails.Values.Where(m => m.ToPid == pid && m.Status != 2 && (m.ExpireAt == 0 || m.ExpireAt > now))
                .OrderByDescending(m => m.Id).Take(50).Select(m => m.Clone()).ToArray());
        if (!_mails.TryGetValue(mailId, out var m)) return (ErrorCode.NotFound, null);
        if (m.ToPid != pid) return (ErrorCode.NoPermission, null);
        if (m.Status == 2) return (ErrorCode.MailAlreadyClaimed, null);
        if (m.ExpireAt > 0 && m.ExpireAt <= now) return (ErrorCode.NotFound, null);
        return (0, new[] { m.Clone() });
    }

    private async Task<IMessage> ClaimAsync(long pid, string orderId, long mailId)
    {
        bool supplied = !string.IsNullOrEmpty(orderId);
        if (!supplied) orderId = Guid.NewGuid().ToString("N");
        if (orderId.Length > 60 || !AssetMethods.ValidId(orderId)) return new ResMail { Code = ErrorCode.InvalidParam };
        var key = (pid, "claim-" + orderId);
        ResMail Reply(int code) => new() { Code = code, OrderId = orderId,
            Message = code == 503 ? "领取待确认，请使用原订单号重试" : code == 409 ? "订单参数冲突" : "" };
        if (!_processing.TryAdd(key, 0)) return Reply(503);
        try
        {
            long deadline = Environment.TickCount64 + 2500;
            var batch = supplied ? await _tradeOrders.FindClaimAsync(pid, orderId) : null;
            if (batch == null)
            {
                if (_tradeRetries.Count >= PendingTradeLimit) return Reply(ErrorCode.RateLimited);
                var plan = await _state.RunAsync(() => SelectClaims(pid, mailId));
                if (plan.Code != 0) return Reply(plan.Code);
                batch = await _tradeOrders.ReserveClaimAsync(pid, orderId, mailId, plan.Mails);
            }
            if (batch.MailId != mailId) return Reply(409);
            int claimed = 0, rejected = 0;
            long coin = 0;
            bool pending = false;
            foreach (var order in batch.Entries)
            {
                int code;
                if (order.ResultCode is int result) code = result;
                else
                {
                    var child = (pid, order.Id);
                    if (!_processing.TryAdd(child, 0)) { pending = true; continue; }
                    try
                    {
                        var retry = new TradeRetry(order, true);
                        int remaining = (int)(deadline - Environment.TickCount64);
                        if (remaining <= 0)
                        {
                            _tradeRetries.TryAdd(child, retry);
                            pending = true;
                            continue;
                        }
                        code = await SubmitTradeAsync(retry, remaining);
                    }
                    finally { _processing.TryRemove(child, out _); }
                }
                if (code == 503) pending = true;
                else if (code != 0) rejected = code;
                else
                {
                    claimed++;
                    coin += order.Settlement.Coin;
                }
            }
            if (pending) return Reply(503);
            if (mailId != 0)
            {
                if (rejected != 0) return Reply(rejected);
                var op = batch.Entries[0].Settlement;
                return new ResMail { OrderId = orderId, MailId = mailId, Coin = op.Coin, ItemTid = op.Tid, ItemNum = op.Num };
            }
            return new ResMail { Code = claimed == 0 ? rejected : 0, OrderId = orderId,
                ClaimedCount = claimed, ClaimedCoin = coin,
                Message = claimed == batch.Entries.Length ? "" : $"未领取 {batch.Entries.Length - claimed} 封" };
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] 领取待确认 pid={pid} order={orderId}", ex);
            return Reply(503);
        }
        finally { _processing.TryRemove(key, out _); }
    }
}
