using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

public sealed partial class TradeService
{
    private readonly TradeOrders _tradeOrders;
    private sealed record TradeRetry(TradeOrder Order, bool Reserved, int Attempts = 0, long Due = 0);
    private readonly ConcurrentDictionary<(long, string), TradeRetry> _tradeRetries = new();
    private readonly ConcurrentDictionary<(long, string), byte> _processing = new();
    private const int PendingTradeLimit = 1024;
    private int _checkingTrades;

    private Task<IMessage> AuctionSellAsync(long pid, ReqAuctionSell req)
        => ExecuteTradeAsync(pid, "sell", req.OrderId, req);
    private Task<IMessage> AuctionBuyAsync(long pid, ReqAuctionBuy req)
        => ExecuteTradeAsync(pid, "buy", req.OrderId, req);
    private Task<IMessage> MailSendAsync(long pid, ReqMailSend req)
        => ExecuteTradeAsync(pid, "send", req.OrderId, req);

    // 只在 actor 内生成首次快照。重放从数据库取回完整快照，不能再扣一次或重新分配邮件号。
    private (int Code, IMessage Plan) PrepareTrade(long pid, IMessage request)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        switch (request)
        {
            case ReqAuctionSell sell:
                byte mode = sell.Mode == 1 ? (byte)1 : (byte)0;
                if (sell.InstanceId <= 0 || sell.Price <= 0 || (mode == 1 && sell.BuyoutPrice > 0 && sell.BuyoutPrice <= sell.Price))
                    return (ErrorCode.InvalidParam, null);
                int duration = mode == 0 ? 48 * 3600 : sell.DurationSeconds <= 0 ? DefaultBidSeconds
                    : Math.Clamp(sell.DurationSeconds, 10, 7200);
                return (0, new RpcEscrowReq
                {
                    InstanceId = sell.InstanceId, AuctionId = _nextAuctionId++, Price = sell.Price,
                    Mode = mode, ExpireAt = now + duration, BuyoutPrice = mode == 1 ? Math.Max(0, sell.BuyoutPrice) : 0
                });
            case ReqAuctionBuy buy:
                if (!_auctions.TryGetValue(buy.AuctionId, out var a)) return (ErrorCode.NotFound, null);
                if (pid == a.SellerPid || a.Mode != 0 || a.Price <= 0) return (ErrorCode.InvalidParam, null);
                if (a.Status != 0 || a.ExpireAt <= now || !_settling.Add(a.Id)) return (ErrorCode.AuctionSold, null);
                return (0, new RpcTradeSettlement
                {
                    AuctionId = a.Id, Coin = -a.Price,
                    Mail = NewMail(a.SellerPid, 0, "拍卖成交", "你的物品已售出",
                        RpcTradeSettlement.SellerIncome(a.Price), 0, 0, 0).ToWrite(),
                    BuyerMail = NewMail(pid, a.SellerPid, "拍卖购得", $"你买下了 {a.Price} 金币的物品",
                        0, a.Tid, a.Num, a.InstanceId).ToWrite()
                });
            case ReqMailSend send:
                if (send.ToPid <= 0 || send.Coin < 0 || send.Title?.Length > 64 || send.Content?.Length > 1024)
                    return (ErrorCode.InvalidParam, null);
                return (0, new RpcTradeSettlement
                {
                    Coin = -send.Coin, Mail = NewMail(send.ToPid, pid,
                        string.IsNullOrWhiteSpace(send.Title) ? "无标题" : send.Title,
                        send.Content ?? "", send.Coin, 0, 0, 0).ToWrite()
                });
            default: throw new ArgumentException("Unknown trade operation");
        }
    }

    private async Task<IMessage> ExecuteTradeAsync(long pid, string kind, string orderId, IMessage request)
    {
        bool supplied = !string.IsNullOrEmpty(orderId);
        if (!supplied) orderId = Guid.NewGuid().ToString("N");
        if (orderId.Length > 60 || !AssetMethods.ValidId(orderId)) return Reply(ErrorCode.InvalidParam);
        // 旧客户端未传号时，响应也能带回可用于查询的订单号。
        switch (request)
        {
            case ReqAuctionSell s: s.OrderId = orderId; break;
            case ReqAuctionBuy b: b.OrderId = orderId; break;
            case ReqMailSend m: m.OrderId = orderId; break;
        }
        string id = "trd-" + orderId;
        var key = (pid, id);
        if (!_processing.TryAdd(key, 0)) return Reply(503);
        try
        {
            var hash = SHA256.HashData(RpcCodec.Serialize(request));
            _tradeRetries.TryGetValue(key, out var retry);
            var order = retry?.Order ?? (supplied ? await _tradeOrders.FindAsync(pid, id) : null);
            if (order != null)
            {
                if (kind != order.Kind || !order.IntentHash.AsSpan().SequenceEqual(hash)) return Reply(409);
                // 历史结果只回包，禁止覆盖此后已售的拍品或已领取的邮件。
                if (order.ResultCode.HasValue) return Reply(order.ResultCode.Value, order);
                retry ??= new TradeRetry(order, true);
            }
            else
            {
                // 依赖长时间不可用时，优先完成已受理原单，避免积累无限的待提交快照。
                if (_tradeRetries.Count >= PendingTradeLimit) return Reply(ErrorCode.RateLimited);
                var plan = await _state.RunAsync(() => PrepareTrade(pid, request));
                if (plan.Code != 0) return Reply(plan.Code);
                order = new TradeOrder(pid, id, kind, hash, plan.Plan);
                retry = new TradeRetry(order, false);
            }
            return Reply(await SubmitTradeAsync(retry), order);
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] 原单查询失败 pid={pid} cmd={id}", ex);
            return Reply(503);
        }
        finally { _processing.TryRemove(key, out _); }

        IMessage Reply(int code, TradeOrder order = null)
        {
            string message = code switch
            {
                409 => "订单参数冲突",
                503 => "结果待确认，请使用原订单号重试",
                _ => ""
            };
            if (kind == "send") return new ResMail { Code = code, Message = message, OrderId = orderId,
                MailId = code == 0 ? order.MailId : 0 };
            return new ResAuction { Code = code, Message = message, OrderId = orderId,
                AuctionId = code == 0 ? order.AuctionId : 0 };
        }
    }

    private async Task<int> SubmitTradeAsync(TradeRetry retry, int totalMs = 2800)
    {
        var order = retry.Order;
        var key = (order.Pid, order.Id);
        try
        {
            if (!retry.Reserved)
            {
                await _tradeOrders.ReserveAsync(order);
                retry = retry with { Reserved = true };
            }
            var response = await RpcClient.For("base").SubmitWithRetryAsync(order.Method, order.Request,
                RpcCodec.MakeOpId(order.Pid, 0, Trace.Next()), order.Id, totalMs);
            if (response.Code != 0) throw new InvalidOperationException($"Unconfirmed RPC {response.Code}");
            var escrow = order.Listing != null ? RpcCodec.Deserialize<RpcEscrowResp>(response.Payload) : null;
            int code = escrow?.Code ?? RpcCodec.Deserialize<RpcAck>(response.Payload).Code;
            await _state.RunAsync(() =>
            {
                if (code == 0)
                {
                    if (order.Kind == "claim")
                    {
                        if (_mails.TryGetValue(order.MailId, out var mail)) mail.Status = 2;
                    }
                    else if (order.Listing is { } a)
                    {
                        _auctions.TryAdd(a.AuctionId, new Auction
                        {
                            Id = a.AuctionId, SellerPid = order.Pid, InstanceId = a.InstanceId, Tid = escrow.Tid,
                            Num = escrow.Num, Price = a.Price, ExpireAt = a.ExpireAt, Mode = a.Mode, BuyoutPrice = a.BuyoutPrice
                        });
                    }
                    else
                    {
                        _mails.TryAdd(order.MailId, RestoreMail(order.Settlement.Mail));
                        if (order.Kind == "buy")
                        {
                            _auctions[order.AuctionId].Status = 1;
                            _mails.TryAdd(order.BuyerMailId, RestoreMail(order.Settlement.BuyerMail));
                        }
                    }
                    if (order.Kind is "send" or "claim") Interlocked.Increment(ref _mailOps);
                    else Interlocked.Increment(ref _auctionOps);
                }
                if (order.Kind == "buy") _settling.Remove(order.AuctionId);
            });
            _tradeRetries.TryRemove(key, out _);
            return code;
        }
        catch (Exception ex)
        {
            int attempts = retry.Attempts + 1;
            int wait = Math.Min(60, 1 << Math.Min(6, attempts));
            _tradeRetries[key] = retry with { Attempts = attempts, Due = Environment.TickCount64 + wait * 1000L };
            Interlocked.Increment(ref _dbFail);
            Log.Error($"[trade] 未决原单 pid={order.Pid} cmd={order.Id} attempts={attempts} {ex.Message}");
            return 503;
        }
    }

    private async Task ReconcileTradesAsync()
    {
        if (_tradeRetries.IsEmpty || Interlocked.Exchange(ref _checkingTrades, 1) != 0) return;
        try
        {
            long now = Environment.TickCount64;
            var due = _tradeRetries.Where(p => p.Value.Due <= now).OrderBy(p => p.Value.Due).Take(16).ToArray();
            foreach (var group in due.Chunk(4))
                await Task.WhenAll(group.Select(async pair =>
                {
                    if (!_processing.TryAdd(pair.Key, 0)) return;
                    try
                    {
                        if (_tradeRetries.TryGetValue(pair.Key, out var current) && current.Due <= now)
                            await SubmitTradeAsync(current);
                    }
                    finally { _processing.TryRemove(pair.Key, out _); }
                }));
        }
        finally { Interlocked.Exchange(ref _checkingTrades, 0); }
    }
}
