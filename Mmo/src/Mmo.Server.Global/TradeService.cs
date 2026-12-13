using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

/// <summary>
/// Trade 服务：**拍卖行 + 邮件**。
///
/// <para>
/// 内存状态由单线程 actor 管理。RPC 处理线程在 actor 外读写原单并调用 Base。
/// </para>
/// <list type="bullet">
/// <item>拍卖表/邮件表只在 actor 线程读写 → 不需要锁，"先到先得"顺序天然确定；</item>
/// <item>上架、固定价成交、发件和竞价先保存原单，Data 将资产与业务结果在同一事务内提交。</item>
/// <item>调 Base 的 RPC（托管/发奖）一律在 actor 之外，避免 3s 超时卡住全服状态。</item>
/// </list>
///
/// <para>
/// **托管语义**：上架时 Base 已把物品从卖家背包扣走；成交后给卖家寄钱（扣 5% 税）、
/// 给买家寄物品；下架把物品寄回卖家。Trade 自己不碰资产——发钱发物都是调 Base。
/// </para>
/// </summary>
public sealed partial class TradeService : IDisposable
{

    /// <summary>竞拍默认时长（秒）。</summary>
    private const int DefaultBidSeconds = 600;

    private readonly Dictionary<long, Auction> _auctions = new();
    private readonly HashSet<long> _settling = new();
    private readonly Queue<PendingBid> _bidRetries = new();
    private readonly ConcurrentDictionary<string, BidSettlement> _unreservedBids = new();
    private int _checkingBids;
    private long _pendingBids;
    private readonly Dictionary<long, Mail> _mails = new();

    private long _nextAuctionId = 1;
    private long _nextMailId = 1;

    /// <summary>内存状态线程（禁止 I/O）。</summary>
    private readonly SingleThreadActor _state = new("trade-state");

    private readonly GlobalDb _db;
    private readonly BidOrders _bidOrders;
    private readonly RpcServer _rpc;

    /// <summary>落库失败次数（数值型资产操作失败必须可见）。</summary>
    private long _dbFail;

    private long _auctionOps;
    private long _mailOps;

    /// <summary>竞价退款次数。</summary>
    private long _refunds;

    private readonly Timer _pruneTimer;

    public TradeService(string connectionString, int port)
    {
        _db = new GlobalDb(connectionString);
        _bidOrders = new BidOrders(connectionString);
        var pendingBids = _bidOrders.LoadPending();
        _tradeOrders = new TradeOrders(connectionString);
        var pendingTrades = _tradeOrders.LoadPending();
        _rpc = new RpcServer("trade", port);
        Register();

        // ---- 启动加载：拍卖/邮件必须在重启后还在 ----
        // 同时把 ID 起点设成 MAX(id)+1：之前固定从 1 开始，重启后会覆盖旧记录的主键。
        long maxAuctionId = 0, maxMailId = 0;

        foreach (var a in _db.LoadAuctions())
        {
            _auctions[a.Id] = a;
            if (a.Id > maxAuctionId) maxAuctionId = a.Id;
        }

        foreach (var m in _db.LoadMails())
        {
            _mails[m.Id] = m;
            if (m.Id > maxMailId) maxMailId = m.Id;
        }

        foreach (var (id, pid, bid, attempts) in pendingBids)
        {
            if (!_auctions.TryGetValue(bid.AuctionId, out var current) || !_settling.Add(bid.AuctionId))
                throw new InvalidOperationException($"Inconsistent outstanding bid auction={bid.AuctionId} cmd={id}");
            var restored = RestoreBid(current, pid, bid);
            if (restored.Mails != null)
                foreach (var mail in restored.Mails) maxMailId = Math.Max(maxMailId, mail.Id);
            _bidRetries.Enqueue(new PendingBid(id, RpcCodec.MakeOpId(pid, 0, Trace.Next()), bid, restored, attempts));
            _pendingBids++;
        }
        foreach (var order in pendingTrades)
        {
            if (order.Kind == "buy" && !_settling.Add(order.AuctionId))
                throw new InvalidOperationException($"Conflicting trade order {order.Id}");
            maxAuctionId = Math.Max(maxAuctionId, order.AuctionId);
            maxMailId = Math.Max(maxMailId, Math.Max(order.MailId, order.BuyerMailId));
            _tradeRetries[(order.Pid, order.Id)] = new TradeRetry(order, true);
        }
        Log.Info($"[trade] restoredBids={_pendingBids} restoredTrades={pendingTrades.Count}");
        _nextAuctionId = maxAuctionId + 1;
        _nextMailId = maxMailId + 1;

        Log.Info($"[trade] 启动加载完成：拍卖 {_auctions.Count} 条（nextId={_nextAuctionId}）、" +
                 $"邮件 {_mails.Count} 条（nextId={_nextMailId}）");

        // 过期清理：只在内存里删，DB 行保留（排障用）
        // 5 秒一次：邮件清理 + 竞拍到点结算（结算要尽量准点）
        _pruneTimer = new Timer(_ => PruneExpired(), null, 5_000, 5_000);
    }

    public void Start() => _rpc.Start();

    public void Dispose()
    {
        try { _pruneTimer?.Dispose(); } catch { }
        _rpc.Dispose();
        _state.Dispose();
    }

    public string Stats =>
        $"stateQ={_state.Depth} auctions={_auctions.Count} mails={_mails.Count} " +
        $"auctionOps={Interlocked.Read(ref _auctionOps)} mailOps={Interlocked.Read(ref _mailOps)} " +
        $"pendingBids={Interlocked.Read(ref _pendingBids)} dbFail={Interlocked.Read(ref _dbFail)} pendingTrades={_tradeRetries.Count} refunds={Interlocked.Read(ref _refunds)}";

    // =================================================================
    //  注册
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.AuctionList, env => GlobalRpc.HandleAsync<ReqAuctionList>(env, AuctionListAsync));
        _rpc.Register(RpcMethod.AuctionSell, env => GlobalRpc.HandleAsync<ReqAuctionSell>(env, AuctionSellAsync));
        _rpc.Register(RpcMethod.AuctionBuy, env => GlobalRpc.HandleAsync<ReqAuctionBuy>(env, AuctionBuyAsync));
        _rpc.Register(RpcMethod.AuctionCancel, env => GlobalRpc.HandleAsync<ReqAuctionCancel>(env, AuctionCancelAsync));
        _rpc.Register(RpcMethod.AuctionBid, env => GlobalRpc.HandleAsync<ReqAuctionBid>(env, AuctionBidAsync));

        _rpc.Register(RpcMethod.MailList, env => GlobalRpc.HandleAsync<ReqMailList>(env, MailListAsync));
        _rpc.Register(RpcMethod.MailSend, env => GlobalRpc.HandleAsync<ReqMailSend>(env, MailSendAsync));
        _rpc.Register(RpcMethod.MailClaim, env => GlobalRpc.HandleAsync<ReqMailClaim>(env, MailClaimAsync));
        _rpc.Register(RpcMethod.MailClaimAll, env => GlobalRpc.HandleAsync<ReqMailClaimAll>(env, MailClaimAllAsync));
    }

    /// <summary>
    /// 定时任务（5 秒一次）：
    /// ① 过期邮件清理（内存）；
    /// ② **竞拍到点结算**：有出价 → 卖家收钱（扣税）+ 买家收物；无人出价 → 物品退回卖家。
    /// <para>actor 内只改内存并产出快照，落库在 actor 外做。</para>
    /// </summary>
    private async void PruneExpired()
    {
        _ = ReconcileBidsAsync();
        _ = ReconcileTradesAsync();
        try
        {
            var result = await _state.RunAsync(() =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                // ---- ① 邮件清理 ----
                var deadMails = new List<long>();

                foreach (var kv in _mails)
                {
                    var m = kv.Value;
                    bool mailExpired = m.ExpireAt > 0 && m.ExpireAt < now;
                    bool claimedLongAgo = m.Status == 2 && m.CreatedAt > 0 && m.CreatedAt < now - 7 * 86400;
                    if (!mailExpired && !claimedLongAgo) continue;
                    deadMails.Add(kv.Key);
                }

                for (int i = 0; i < deadMails.Count; i++) _mails.Remove(deadMails[i]);

                // ---- ② 拍卖：一口价过期下架 / 竞拍到点结算 ----
                var expired = new List<(Auction next, Mail[] mails)>();
                foreach (var current in _auctions.Values)
                {
                    if (current.Status != 0 || current.ExpireAt <= 0 || current.ExpireAt > now ||
                        !_settling.Add(current.Id)) continue;

                    var next = current.Clone();
                    if (next.Mode == 1 && next.CurBidder > 0)
                    {
                        next.Status = 1;
                        var seller = NewMail(next.SellerPid, 0, "竞拍成交",
                            $"你的物品以 {next.CurBid} 金币成交", RpcTradeSettlement.SellerIncome(next.CurBid), 0, 0, 0);
                        var buyer = NewMail(next.CurBidder, next.SellerPid, "竞拍得标",
                            $"你以 {next.CurBid} 金币竞得物品", 0, next.Tid, next.Num, next.InstanceId);
                        expired.Add((next, new[] { seller, buyer }));
                    }
                    else
                    {
                        next.Status = 3;
                        var back = NewMail(next.SellerPid, 0, next.Mode == 0 ? "拍卖到期" : "竞拍流拍",
                            "物品已退回", 0, next.Tid, next.Num, next.InstanceId);
                        expired.Add((next, new[] { back }));
                    }
                }
                return (deadMails, expired);
            }).ConfigureAwait(false);

            foreach (var (next, mails) in result.expired)
                await CommitAuctionAsync(next, next.BidCount, mails).ConfigureAwait(false);

            if (result.deadMails.Count > 0)
                Log.Info($"[trade] 清理过期邮件 {result.deadMails.Count} 条（内存）");
        }
        catch (Exception ex)
        {
            Log.Error("[trade] 定时清理/竞拍结算失败", ex);
        }
    }

    private async Task<bool> CommitAuctionAsync(Auction next, int previousBidCount, params Mail[] mails)
    {
        if (!_db.TransitionAuction(next, previousBidCount, mails))
        {
            Interlocked.Increment(ref _dbFail);
            Log.Error($"[trade] 拍品变更未确认，保留锁定待核对 auction={next.Id} bidder={next.CurBidder}");
            return false;
        }
        return await _state.RunAsync(() =>
        {
            _auctions[next.Id] = next;
            foreach (var mail in mails) _mails[mail.Id] = mail;
            _settling.Remove(next.Id);
            return true;
        }).ConfigureAwait(false);
    }

    // =================================================================
    //  拍卖
    // =================================================================

    private Task<IMessage> AuctionListAsync(long pid, ReqAuctionList req)
        => _state.RunAsync<IMessage>(() =>
        {
            int page = req.Page <= 0 ? 1 : req.Page;
            int size = req.PageSize <= 0 ? 20 : Math.Min(req.PageSize, 100);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var list = _auctions.Values
                .Where(a => a.Status == 0 && !_settling.Contains(a.Id) && a.ExpireAt > now)
                .OrderBy(a => a.Price)
                .Skip((page - 1) * size)
                .Take(size)
                .Select(a => new AuctionItem
                {
                    AuctionId = a.Id,
                    SellerPid = a.SellerPid,
                    InstanceId = a.InstanceId,
                    Tid = a.Tid,
                    Num = a.Num,
                    Price = a.Price,
                    ExpireAt = a.ExpireAt,
                    Mode = a.Mode,
                    CurBid = a.CurBid,
                    BuyoutPrice = a.BuyoutPrice,
                    MinNext = MinNextBid(a),
                    BidCount = a.BidCount,
                })
                .ToArray();

            return new ResAuction { Code = 0, Items = list };
        });

    /// <summary>下一次出价的最小值：首次 = 起拍价；之后 = 当前价 + max(1, 5%)。</summary>
    private static long MinNextBid(Auction a) => BidSettlement.Minimum(a.Price, a.CurBid);

    private sealed class BidApply
    {
        public bool Ok;
        public int Code;
        public string Message = "";
        public Auction Snapshot;
        public long PrevBidder;
        public long PrevBid;
        public Mail[] Mails;
    }

    private sealed record PendingBid(string Id, string Op, BidSettlement Bid, BidApply Apply,
        int Attempts = 0, long Due = 0, bool Reserved = true);

    private static Mail RestoreMail(TradeMailWrite mail)
    {
        var item = MailAttachment.Decode(mail.Attachment);
        return new Mail
        {
            Id = mail.Id, ToPid = mail.ToPid, FromPid = mail.FromPid, Title = mail.Title,
            Content = mail.Content, Coin = item.Coin, ItemTid = item.Tid, ItemNum = item.Num,
            InstanceId = item.InstanceId, CreatedAt = mail.CreatedAt, ExpireAt = mail.ExpireAt
        };
    }

    private static BidApply RestoreBid(Auction current, long pid, BidSettlement bid)
    {
        var next = current.Clone();
        next.CurBidder = pid;
        next.CurBid = bid.Price;
        next.BidCount = checked(bid.PreviousCount + 1);
        Mail[] mails = null;
        if (bid.SellerMail != null)
        {
            next.Status = 1;
            mails = new[] { RestoreMail(bid.SellerMail), RestoreMail(bid.BuyerMail) };
        }
        return new BidApply { Snapshot = next, Mails = mails };
    }

    private Task FinishBidAsync(BidApply apply, int code) => _state.RunAsync(() =>
    {
        long auction = apply.Snapshot.Id;
        if (code == ErrorCode.Ok)
        {
            _auctions[auction] = apply.Snapshot;
            if (apply.Mails != null) foreach (var mail in apply.Mails) _mails.TryAdd(mail.Id, mail);
        }
        _settling.Remove(auction);
    });

    private async Task ReconcileBidsAsync()
    {
        if (Interlocked.Read(ref _pendingBids) == 0 || Interlocked.Exchange(ref _checkingBids, 1) != 0) return;
        try
        {
            var due = await _state.RunAsync(() =>
            {
                var batch = new List<PendingBid>(16);
                long now = Environment.TickCount64;
                for (int n = _bidRetries.Count; n > 0 && batch.Count < 16; n--)
                {
                    var pending = _bidRetries.Dequeue();
                    if (pending.Due > now) _bidRetries.Enqueue(pending);
                    else batch.Add(pending);
                }
                return batch;
            });
            await Task.WhenAll(due.Select(CheckBidAsync));
        }
        catch (Exception ex) { Log.Error("[trade] 竞价核对任务失败", ex); }
        finally { Volatile.Write(ref _checkingBids, 0); }
    }

    private async Task CheckBidAsync(PendingBid pending)
    {
        try
        {
            if (!pending.Reserved)
            {
                await _bidOrders.ReserveAsync(pending.Id, RpcCodec.PidOf(pending.Op), pending.Bid);
                pending = pending with { Reserved = true };
                _unreservedBids.TryRemove(pending.Id, out _);
            }
            var response = await RpcClient.For("base").SubmitAsync(RpcMethod.CommitBid, pending.Bid,
                pending.Op, pending.Id, true, 2000);
            if (response.Code == 0 && response.Payload?.Length > 0)
            {
                int code = RpcCodec.Deserialize<RpcAck>(response.Payload).Code;
                await FinishBidAsync(pending.Apply, code);
                Interlocked.Decrement(ref _pendingBids);
                Log.Info($"[trade] bid reconciled auction={pending.Bid.AuctionId} cmd={pending.Id} code={code}");
                return;
            }
        }
        catch (Exception ex) { Log.Error($"[trade] 竞价查单异常 cmd={pending.Id}", ex); }

        try { if (pending.Reserved) await _bidOrders.RecordRetryAsync(pending.Id); }
        catch (Exception ex) { Log.Warn($"[trade] 记录重试失败 cmd={pending.Id} {ex.Message}"); }
        int attempts = pending.Attempts + 1;
        if (attempts >= 5) Log.Error($"[trade] 长期待确认 auction={pending.Bid.AuctionId} cmd={pending.Id}");
        long delay = Math.Min(300_000, 5000 << Math.Min(6, attempts));
        await _state.RunAsync(() => _bidRetries.Enqueue(pending with
            { Attempts = attempts, Due = Environment.TickCount64 + delay }));
    }

    /// <summary>
    /// 出价。金币在出价时**从买家扣除（冻结）**：
    /// 被超越 → 退回上一位出价人；成交 → 卖家收钱（扣税）；被抢先或已结束的出价不扣款。
    /// 因此不存在"出价不付钱"或"结算时余额不足"的情况。
    /// </summary>
    private async Task<IMessage> AuctionBidAsync(long pid, ReqAuctionBid req)
    {
        bool supplied = !string.IsNullOrEmpty(req.OrderId);
        string orderId = supplied ? req.OrderId : Guid.NewGuid().ToString("N");
        if (orderId.Length > 60 || !AssetMethods.ValidId(orderId))
            return new ResAuctionBid { Code = ErrorCode.InvalidParam, AuctionId = req.AuctionId };
        // bid_order 的主键全局唯一，客户端给的号只在玩家内唯一。
        string id = "bid-" + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes($"{pid}:{orderId}")))[..60];
        var key = (pid, id);
        ResAuctionBid Pending(int code = 503) => new() { Code = code, AuctionId = req.AuctionId, OrderId = orderId,
            Message = code == 409 ? "订单参数冲突" : "出价结果待核对" };
        if (!_processing.TryAdd(key, 0)) return Pending();
        try
        {
            if (_unreservedBids.TryGetValue(id, out var pending))
                return Pending(pending.AuctionId == req.AuctionId && pending.Price == req.Price ? 503 : 409);
            var reply = supplied ? await _bidOrders.FindAsync(pid, id, req) : null;
            reply ??= await PlaceBidAsync(pid, id, req);
            reply.OrderId = orderId;
            return reply;
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] 竞价查单失败 pid={pid} cmd={id}", ex);
            return Pending();
        }
        finally { _processing.TryRemove(key, out _); }
    }

    private async Task<ResAuctionBid> PlaceBidAsync(long pid, string id, ReqAuctionBid req)
    {
        if (Interlocked.Read(ref _pendingBids) >= PendingTradeLimit)
            return new ResAuctionBid { Code = ErrorCode.RateLimited, AuctionId = req.AuctionId };
        // 只在 actor 内预留拍品和邮件号，扣款与拍品条件更新由同一个事务裁决。
        var apply = await _state.RunAsync(() =>
        {
            if (!_auctions.TryGetValue(req.AuctionId, out var a))
                return new BidApply { Code = ErrorCode.NotFound, Message = "拍卖不存在" };
            if (a.Status != 0 || _settling.Contains(a.Id) || a.ExpireAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                return new BidApply { Code = ErrorCode.AuctionSold, Message = "拍品已结束或正在结算" };
            if (a.Mode != 1 || a.SellerPid == pid)
                return new BidApply { Code = ErrorCode.InvalidParam, Message = "不可竞拍" };

            if (req.Price < MinNextBid(a))
                return new BidApply { Ok = false, Code = ErrorCode.InvalidParam, Message = "出价被抢先，请刷新" };

            _settling.Add(a.Id);
            a = a.Clone();
            long prevBidder = a.CurBidder, prevBid = a.CurBid;

            a.CurBid = req.Price;
            a.CurBidder = pid;
            a.BidCount++;

            bool buyout = a.BuyoutPrice > 0 && req.Price >= a.BuyoutPrice;
            Mail[] mails = null;

            if (buyout)
            {
                long income = RpcTradeSettlement.SellerIncome(a.CurBid);

                var toSeller = NewMail(a.SellerPid, 0, "竞拍成交",
                    $"你的物品以 {a.CurBid} 金币成交（一口价）", income, 0, 0, 0);
                var toBuyer = NewMail(pid, a.SellerPid, "竞拍得标",
                    $"你以 {a.CurBid} 金币竞得物品", 0, a.Tid, a.Num, a.InstanceId);

                mails = new[] { toSeller, toBuyer };
                a.Status = 1;
            }

            return new BidApply
            {
                Ok = true,
                Snapshot = a.Clone(),
                PrevBidder = prevBidder,
                PrevBid = prevBid,
                Mails = mails,
            };
        }).ConfigureAwait(false);

        if (!apply.Ok)
            return new ResAuctionBid { Code = apply.Code, AuctionId = req.AuctionId, Message = apply.Message };

        var bid = new BidSettlement
        {
            AuctionId = req.AuctionId, PreviousCount = apply.Snapshot.BidCount - 1,
            PreviousBidder = apply.PrevBidder, PreviousBid = apply.PrevBid, Price = req.Price,
            SellerMail = apply.Mails?[0].ToWrite(), BuyerMail = apply.Mails?[1].ToWrite(), EndAt = apply.Snapshot.ExpireAt
        };
        var client = RpcClient.For("base");
        var op = RpcCodec.MakeOpId(pid, 0, Trace.Next());
        bool reserved = false;
        int code;
        try
        {
            await _bidOrders.ReserveAsync(id, pid, bid);
            reserved = true;
            var response = await client.SubmitAsync(RpcMethod.CommitBid, bid, op, id, false, 1800);
            if (response.Code >= 500)
                response = await client.SubmitAsync(RpcMethod.CommitBid, bid, op, id, true, 800);
            if (response.Code != 0 || response.Payload?.Length is null or 0)
                throw new InvalidOperationException($"Unconfirmed bid RPC {response.Code}");
            code = RpcCodec.Deserialize<RpcAck>(response.Payload).Code;
        }
        catch (Exception ex)
        {
            if (!reserved) _unreservedBids[id] = bid;
            await _state.RunAsync(() => _bidRetries.Enqueue(new PendingBid(id, op, bid, apply, Reserved: reserved)));
            Interlocked.Increment(ref _pendingBids);
            Log.Error($"[trade] 竞价待确认 auction={req.AuctionId} pid={pid} cmd={id} reserved={reserved} {ex.Message}");
            return new ResAuctionBid { Code = 503, AuctionId = req.AuctionId, Message = "出价结果待核对" };
        }

        await FinishBidAsync(apply, code);
        if (code != ErrorCode.Ok)
            return BidOrders.Result(bid, code);

        // 退款意图已随新出价持久化。这里尝试立即到账，超时或崩溃由恢复任务接续。
        if (bid.PreviousBidder > 0 && bid.PreviousBid > 0)
        {
            var refund = await client.SubmitAsync(RpcMethod.GrantReward, bid.Refund,
                RpcCodec.MakeOpId(bid.PreviousBidder, 0, Trace.Next()), bid.RefundId, false, 800);
            if (refund.Code == 0 && RpcCodec.Deserialize<RpcAck>(refund.Payload).Code == 0)
                Interlocked.Increment(ref _refunds);
            else Log.Warn($"[trade] 退款待核对 cmd={bid.RefundId}");
        }

        Interlocked.Increment(ref _auctionOps);

        return BidOrders.Result(bid, code);
    }

    private async Task<IMessage> AuctionCancelAsync(long pid, ReqAuctionCancel req)
    {
        Auction next = null;
        Mail back = null;
        int code = await _state.RunAsync(() =>
        {
            if (!_auctions.TryGetValue(req.AuctionId, out var a)) return ErrorCode.NotFound;
            if (a.SellerPid != pid) return ErrorCode.NoPermission;
            if (a.Status != 0 || a.CurBidder > 0 || !_settling.Add(a.Id)) return ErrorCode.AuctionSold;

            next = a.Clone();
            next.Status = 2;
            back = NewMail(a.SellerPid, 0, "拍卖下架", "物品已退回", 0, a.Tid, a.Num, a.InstanceId);
            return ErrorCode.Ok;
        }).ConfigureAwait(false);

        if (code != ErrorCode.Ok) return new ResAuction { Code = code };
        if (!await CommitAuctionAsync(next, next.BidCount, back).ConfigureAwait(false))
            return new ResAuction { Code = ErrorCode.SystemErr };
        Interlocked.Increment(ref _auctionOps);
        return new ResAuction { Code = 0, AuctionId = next.Id };
    }

    // =================================================================
    //  邮件
    // =================================================================

    private Task<IMessage> MailListAsync(long pid, ReqMailList _)
        => _state.RunAsync<IMessage>(() =>
        {
            var list = _mails.Values
                .Where(m => m.ToPid == pid && m.Status != 2)
                .OrderByDescending(m => m.Id)
                .Take(50)
                .Select(m => new MailInfo
                {
                    MailId = m.Id,
                    FromPid = m.FromPid,
                    Title = m.Title,
                    Content = m.Content,
                    Coin = m.Coin,
                    ItemTid = m.ItemTid,
                    ItemNum = m.ItemNum,
                    Status = m.Status,
                    CreatedAt = m.CreatedAt,
                })
                .ToArray();

            return new ResMail { Code = 0, Mails = list };
        });

    /// <summary>内部发信（拍卖成交/下架/系统补偿都走它）。只在 actor 线程执行。</summary>
    private Mail NewMail(long toPid, long fromPid, string title, string content,
                         long coin, int itemTid, int itemNum, long instanceId)
    {
        var m = new Mail
        {
            Id = _nextMailId++,
            ToPid = toPid,
            FromPid = fromPid,
            Title = title,
            Content = content,
            Coin = coin,
            ItemTid = itemTid,
            ItemNum = itemNum,
            InstanceId = instanceId,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ExpireAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30L * 24 * 3600,
        };

        return m;
    }
}
