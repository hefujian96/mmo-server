using System;
using System.Collections.Generic;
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
/// 线程模型：**单线程 actor（内存状态）+ handler 线程同步落库 + actor 外调 Base**。
/// </para>
/// <list type="bullet">
/// <item>拍卖表/邮件表只在 actor 线程读写 → 不需要锁，"先到先得"顺序天然确定；</item>
/// <item>DB 写由 handler 线程在 actor **之外**同步执行，**回包前一定落库**——
///       拍卖/邮件涉及资产，不能用异步写回（崩溃会丢记录、甚至物品凭空消失）；</item>
/// <item>调 Base 的 RPC（托管/发奖）一律在 actor 之外，避免 3s 超时卡住全服状态。</item>
/// </list>
///
/// <para>
/// **托管语义**：上架时 Base 已把物品从卖家背包扣走；成交后给卖家寄钱（扣 5% 税）、
/// 给买家寄物品；下架把物品寄回卖家。Trade 自己不碰资产——发钱发物都是调 Base。
/// </para>
/// </summary>
public sealed class TradeService : IDisposable
{

    /// <summary>竞拍默认时长（秒）。</summary>
    private const int DefaultBidSeconds = 600;

    /// <summary>每次加价幅度（当前价的百分比，至少 1 金币）。</summary>
    private const int BidIncrementPercent = 5;

    private readonly Dictionary<long, Auction> _auctions = new();
    private readonly HashSet<long> _settling = new();
    private readonly Dictionary<long, Mail> _mails = new();

    private long _nextAuctionId = 1;
    private long _nextMailId = 1;

    /// <summary>内存状态线程（禁止 I/O）。</summary>
    private readonly SingleThreadActor _state = new("trade-state");

    private readonly GlobalDb _db;
    private readonly RpcServer _rpc;

    /// <summary>落库失败次数（数值型资产操作失败必须可见）。</summary>
    private long _dbFail;

    private long _auctionOps;
    private long _mailOps;

    /// <summary>补偿次数（托管/领奖失败后回滚成功的次数）与退款次数。</summary>
    private long _compensations;
    private long _refunds;

    private readonly Timer _pruneTimer;

    public TradeService(string connectionString, int port)
    {
        _db = new GlobalDb(connectionString);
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
        $"dbFail={Interlocked.Read(ref _dbFail)} comp={Interlocked.Read(ref _compensations)} refunds={Interlocked.Read(ref _refunds)}";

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
    //  调 Base（Trade 不碰资产）—— 只在 actor 外调用
    // =================================================================

    /// <summary>
    /// 调 Base。**必须 await**：之前在车道线程上 <c>.GetAwaiter().GetResult()</c>，
    /// 拍卖高峰时会把 RPC 车道的线程全堵住（一次 Base 抖动 = 一批玩家请求排队）。
    /// </summary>
    private static async Task<RpcEnvelope> CallBaseAsync(RpcMethod method, IMessage req, long pid)
    {
        try
        {
            return await RpcClient.For("base")
                .CallAsync(method, req, 3000, idempotent: false,
                           opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] 调 Base {method} 失败", ex);
            return new RpcEnvelope { Code = ErrorCode.SystemErr };
        }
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

    private async Task<IMessage> AuctionSellAsync(long pid, ReqAuctionSell req)
    {
        if (req.Price <= 0)
            return new ResAuction { Code = ErrorCode.InvalidParam, Message = "价格非法" };

        byte mode = req.Mode == 1 ? (byte)1 : (byte)0;

        long buyout = 0;
        int duration;

        if (mode == 1)
        {
            // 竞价：price = 起拍价，buyout = 可选一口价，时长夹在 [10, 7200] 秒
            if (req.BuyoutPrice > 0 && req.BuyoutPrice <= req.Price)
                return new ResAuction { Code = ErrorCode.InvalidParam, Message = "一口价必须高于起拍价" };

            buyout = req.BuyoutPrice;
            duration = req.DurationSeconds <= 0 ? DefaultBidSeconds : Math.Clamp(req.DurationSeconds, 10, 7200);
        }
        else
        {
            duration = 48 * 3600;
        }

        // 托管：物品从卖家背包原子扣走（在 Base 里完成）—— actor 之外
        var escrowResp = await CallBaseAsync(RpcMethod.EscrowItem, new RpcEscrowReq { InstanceId = req.InstanceId }, pid).ConfigureAwait(false);
        var escrow = RpcCodec.Deserialize<RpcEscrowResp>(escrowResp.Payload);

        if (escrowResp.Code != 0 || escrow.Code != 0)
        {
            int code = escrow.Code != 0 ? escrow.Code : escrowResp.Code;
            Log.Warn($"[trade] 托管失败 pid={pid} inst={req.InstanceId} code={code}");
            return new ResAuction { Code = code, Message = "上架失败" };
        }

        int escrowTid = escrow.Tid;
        int escrowNum = escrow.Num;

        // 托管已经成功（物品已从背包扣走）。从这里开始**任何失败都必须把物品退回去**，
        // 否则玩家平白丢一件东西（托管成功 + 写拍卖失败 = 物品凭空消失）。
        Auction auction;

        try
        {
            auction = await _state.RunAsync(() =>
            {
                var a = new Auction
                {
                    Id = _nextAuctionId++,
                    SellerPid = pid,
                    InstanceId = req.InstanceId,
                    Tid = escrowTid,
                    Num = escrowNum <= 0 ? 1 : escrowNum,
                    Price = req.Price,
                    Status = 0,
                    ExpireAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + duration,
                    Mode = mode,
                    BuyoutPrice = buyout,
                };

                // 落库确认后才允许购买或撤销。

                return a.Clone();
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] 上架进 actor 失败 pid={pid} inst={req.InstanceId}", ex);
            await RefundEscrowAsync(pid, escrowTid, escrowNum, "拍卖上架失败").ConfigureAwait(false);
            return new ResAuction { Code = ErrorCode.SystemErr, Message = "上架失败，物品已退回" };
        }

        // 落库（actor 外）。失败 → 撤销内存里的拍卖 + 退回物品。
        if (!_db.SaveAuction(auction))
        {
            Interlocked.Increment(ref _dbFail);
            Interlocked.Increment(ref _compensations);

            await RefundEscrowAsync(pid, escrowTid, escrowNum, "拍卖落库失败").ConfigureAwait(false);

            return new ResAuction { Code = ErrorCode.SystemErr, Message = "上架失败，物品已退回" };
        }

        await _state.RunAsync(() => _auctions[auction.Id] = auction).ConfigureAwait(false);
        Interlocked.Increment(ref _auctionOps);
        return new ResAuction { Code = 0, AuctionId = auction.Id };
    }

    /// <summary>
    /// 把托管出去的物品退回（补偿）。退不回去就是真的丢东西了：必须记 Error 并计数。
    /// </summary>
    private async Task RefundEscrowAsync(long pid, int tid, int num, string reason)
    {
        var resp = await CallBaseAsync(RpcMethod.AddItem,
            new RpcAddItemReq { Tid = tid, Num = num <= 0 ? 1 : num, Reason = "auction_refund" }, pid)
            .ConfigureAwait(false);

        int code = resp?.Code == 0 && resp.Payload != null ? RpcCodec.Deserialize<RpcAck>(resp.Payload).Code : ErrorCode.SystemErr;

        if (code == ErrorCode.Ok)
        {
            Interlocked.Increment(ref _refunds);
            Log.Warn($"[trade] 补偿退回物品 pid={pid} tid={tid} num={num}（{reason}）");
        }
        else
        {
            Log.Error($"[trade] 补偿失败！pid={pid} tid={tid} num={num} code={code}（{reason}）—— 需要人工补发");
        }
    }

    /// <summary>下一次出价的最小值：首次 = 起拍价；之后 = 当前价 + max(1, 5%)。</summary>
    private static long MinNextBid(Auction a)
    {
        long inc = Math.Max(1L, a.CurBid * BidIncrementPercent / 100);
        return Math.Max(a.Price, a.CurBid + inc);
    }

    private sealed class BidPlan
    {
        public int Code;
        public string Message = "";
        public long Price;
        public long PrevBidder;
        public long PrevBid;
    }

    private sealed class BidApply
    {
        public bool Ok;
        public int Code;
        public string Message = "";
        public Auction Snapshot;
        public long PrevBidder;
        public long PrevBid;
        public bool BoughtOut;
        public Mail[] Mails;
        public long EndAt;
    }

    /// <summary>
    /// 出价。金币在出价时**从买家扣除（冻结）**：
    /// 被超越 → 退回上一位出价人；成交 → 卖家收钱（扣税）；被抢先/已结束 → 立刻退回自己。
    /// 因此不存在"出价不付钱"或"结算时余额不足"的情况。
    /// </summary>
    private async Task<IMessage> AuctionBidAsync(long pid, ReqAuctionBid req)
    {
        // ① actor 内：只读校验
        var plan = await _state.RunAsync(() =>
        {
            if (!_auctions.TryGetValue(req.AuctionId, out var a))
                return new BidPlan { Code = ErrorCode.NotFound, Message = "拍卖不存在" };

            if (a.Status != 0 || _settling.Contains(a.Id)) return new BidPlan { Code = ErrorCode.AuctionSold, Message = "已结束" };
            if (a.Mode != 1) return new BidPlan { Code = ErrorCode.InvalidParam, Message = "不是竞拍" };
            if (a.SellerPid == pid) return new BidPlan { Code = ErrorCode.InvalidParam, Message = "不能拍自己的" };

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (a.ExpireAt <= now) return new BidPlan { Code = ErrorCode.AuctionSold, Message = "已结束" };

            long min = MinNextBid(a);
            if (req.Price < min) return new BidPlan { Code = ErrorCode.InvalidParam, Message = $"出价太低，至少 {min}" };

            return new BidPlan { Code = 0, Price = req.Price, PrevBidder = a.CurBidder, PrevBid = a.CurBid };
        }).ConfigureAwait(false);

        if (plan.Code != ErrorCode.Ok)
            return new ResAuctionBid { Code = plan.Code, AuctionId = req.AuctionId, Message = plan.Message };

        // ② actor 外：冻结出价金币
        if (!await EscrowCoinAsync(pid, plan.Price, "auction_bid").ConfigureAwait(false))
            return new ResAuctionBid { Code = ErrorCode.NotEnoughCoin, AuctionId = req.AuctionId, Message = "金币不足" };

        // ③ actor 内：应用出价（再校验一次，可能被别人抢先），产出快照/邮件/待退款人
        var apply = await _state.RunAsync(() =>
        {
            if (!_auctions.TryGetValue(req.AuctionId, out var a) || a.Status != 0 || a.Mode != 1 || _settling.Contains(a.Id))
                return new BidApply { Ok = false, Code = ErrorCode.AuctionSold, Message = "已结束" };

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (a.ExpireAt <= now)
                return new BidApply { Ok = false, Code = ErrorCode.AuctionSold, Message = "已结束" };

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
                BoughtOut = buyout,
                Mails = mails,
                EndAt = a.ExpireAt,
            };
        }).ConfigureAwait(false);

        if (!apply.Ok)
        {
            // 抢输/已结束：把刚冻结的金币退回自己
            await RefundCoinAsync(pid, plan.Price, "auction_bid_refund").ConfigureAwait(false);
            return new ResAuctionBid { Code = apply.Code, AuctionId = req.AuctionId, Message = apply.Message };
        }

        // ④ actor 外：落库 + 退上一位出价人
        if (!await CommitAuctionAsync(apply.Snapshot, apply.Snapshot.BidCount - 1,
                apply.Mails ?? Array.Empty<Mail>()).ConfigureAwait(false))
            return new ResAuctionBid { Code = ErrorCode.SystemErr, AuctionId = req.AuctionId, Message = "出价结果待核对" };

        if (apply.PrevBidder > 0 && apply.PrevBid > 0)
            await RefundCoinAsync(apply.PrevBidder, apply.PrevBid, "auction_outbid").ConfigureAwait(false);

        Interlocked.Increment(ref _auctionOps);

        return new ResAuctionBid
        {
            Code = 0,
            AuctionId = req.AuctionId,
            CurBid = apply.Snapshot.CurBid,
            MinNext = MinNextBid(apply.Snapshot),
            EndAt = apply.EndAt,
            BoughtOut = apply.BoughtOut,
        };
    }

    /// <summary>冻结金币（扣款）。返回 false = 余额不足或服务异常。</summary>
    private static async Task<bool> EscrowCoinAsync(long pid, long amount, string reason)
    {
        if (amount <= 0) return true;

        var env = await CallBaseAsync(RpcMethod.AddCoin,
            new RpcAddCoinReq { Delta = -amount, Reason = reason }, pid).ConfigureAwait(false);

        return AckOk(env);
    }

    /// <summary>退回冻结金币。失败必须记 Error（等于吞了玩家的钱）。</summary>
    private async Task RefundCoinAsync(long pid, long amount, string reason)
    {
        if (amount <= 0) return;

        var env = await CallBaseAsync(RpcMethod.AddCoin,
            new RpcAddCoinReq { Delta = amount, Reason = reason }, pid).ConfigureAwait(false);

        if (AckOk(env))
        {
            Interlocked.Increment(ref _refunds);
        }
        else
        {
            Interlocked.Increment(ref _compensations);
            Log.Error($"[trade] 退冻结金币失败 pid={pid} amount={amount}（{reason}）—— 需要人工补发");
        }
    }

    private static bool AckOk(RpcEnvelope env)
        => env?.Code == 0 && env.Payload != null && RpcCodec.Deserialize<RpcAck>(env.Payload).Code == ErrorCode.Ok;

    private static async Task<int> SettleAsync(long pid, RpcTradeSettlement op)
    {
        var env = await CallBaseAsync(RpcMethod.TradeSettlement, op, pid).ConfigureAwait(false);
        return env?.Code == 0 && env.Payload?.Length > 0
            ? RpcCodec.Deserialize<RpcAck>(env.Payload).Code : ErrorCode.SystemErr;
    }

    private async Task<IMessage> AuctionBuyAsync(long pid, ReqAuctionBuy req)
    {
        // actor 内预留拍品和邮件号。事务提交之前，双方都不能看到邮件。
        Mail seller = null, buyer = null;
        var op = await _state.RunAsync(() =>
        {
            if (!_auctions.TryGetValue(req.AuctionId, out var a)) return (ErrorCode.NotFound, 0L);
            if (pid == a.SellerPid || a.Mode != 0 || a.Price <= 0) return (ErrorCode.InvalidParam, 0L);
            if (a.Status != 0 || a.ExpireAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || !_settling.Add(a.Id))
                return (ErrorCode.AuctionSold, 0L);

            seller = NewMail(a.SellerPid, 0, "拍卖成交", "你的物品已售出",
                RpcTradeSettlement.SellerIncome(a.Price), 0, 0, 0);
            buyer = NewMail(pid, a.SellerPid, "拍卖购得", $"你买下了 {a.Price} 金币的物品",
                0, a.Tid, a.Num, a.InstanceId);
            return (ErrorCode.Ok, a.Price);
        }).ConfigureAwait(false);
        if (op.Item1 != ErrorCode.Ok) return new ResAuction { Code = op.Item1 };

        int code = await SettleAsync(pid, new RpcTradeSettlement
        {
            AuctionId = req.AuctionId, Coin = -op.Item2, Mail = seller.ToWrite(), BuyerMail = buyer.ToWrite()
        }).ConfigureAwait(false);

        await _state.RunAsync(() =>
        {
            // 未知结果禁止回到可取消状态，避免超时后把已售物品退给卖家。
            if (code == ErrorCode.SystemErr)
            {
                Interlocked.Increment(ref _dbFail);
                Log.Error($"[trade] 成交未确认，锁定拍品待核对 auction={req.AuctionId} buyer={pid}");
                return false;
            }
            _settling.Remove(req.AuctionId);
            if (code != ErrorCode.Ok) return false;
            _auctions[req.AuctionId].Status = 1;
            _mails[seller.Id] = seller;
            _mails[buyer.Id] = buyer;
            Interlocked.Increment(ref _auctionOps);
            return true;
        }).ConfigureAwait(false);
        return new ResAuction { Code = code, AuctionId = req.AuctionId };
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

    private async Task<IMessage> MailSendAsync(long pid, ReqMailSend req)
    {
        if (req.ToPid <= 0 || req.Coin < 0 || req.Title?.Length > 64 || req.Content?.Length > 1024)
            return new ResMail { Code = ErrorCode.InvalidParam };

        var mail = await _state.RunAsync(() => NewMail(req.ToPid, pid,
            string.IsNullOrWhiteSpace(req.Title) ? "无标题" : req.Title,
            req.Content ?? "", req.Coin, 0, 0, 0)).ConfigureAwait(false);

        // 玩家寄出的金币必须从发件人余额扣除，自寄也不能凭空增加资产。
        int code = await SettleAsync(pid, new RpcTradeSettlement
        {
            Coin = -req.Coin, Mail = mail.ToWrite()
        }).ConfigureAwait(false);
        if (code != ErrorCode.Ok) return new ResMail { Code = code };
        await _state.RunAsync(() => _mails[mail.Id] = mail).ConfigureAwait(false);
        return new ResMail { Code = 0, MailId = mail.Id };
    }

    private async Task<IMessage> MailClaimAsync(long pid, ReqMailClaim req)
    {
        var plan = await _state.RunAsync(() =>
        {
            if (!_mails.TryGetValue(req.MailId, out var m)) return (ErrorCode.NotFound, (Mail)null);
            if (m.ToPid != pid) return (ErrorCode.NoPermission, (Mail)null);
            if (m.Status == 2) return (ErrorCode.MailAlreadyClaimed, (Mail)null);
            if (m.ExpireAt > 0 && m.ExpireAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                return (ErrorCode.NotFound, (Mail)null);
            return (ErrorCode.Ok, m.Clone());
        }).ConfigureAwait(false);

        if (plan.Item1 != ErrorCode.Ok) return new ResMail { Code = plan.Item1 };
        var mail = plan.Item2;
        int code = await SettleAsync(pid, new RpcTradeSettlement
        {
            ClaimId = mail.Id, Coin = mail.Coin, Tid = mail.ItemTid, Num = mail.ItemNum, InstanceId = mail.InstanceId
        }).ConfigureAwait(false);
        if (code != ErrorCode.Ok) return new ResMail { Code = code };

        await _state.RunAsync(() =>
        {
            if (_mails.TryGetValue(mail.Id, out var current)) current.Status = 2;
            return true;
        }).ConfigureAwait(false);
        Interlocked.Increment(ref _mailOps);
        return new ResMail { Code = 0, MailId = mail.Id, Coin = mail.Coin, ItemTid = mail.ItemTid, ItemNum = mail.ItemNum };
    }

    private async Task<IMessage> MailClaimAllAsync(long pid, ReqMailClaimAll _)
    {
        var ids = await _state.RunAsync(() =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return _mails.Values.Where(m => m.ToPid == pid && m.Status != 2 && (m.ExpireAt == 0 || m.ExpireAt > now))
                .OrderByDescending(m => m.Id).Take(50).Select(m => m.Id).ToArray();
        }).ConfigureAwait(false);

        int claimed = 0;
        long coin = 0;
        foreach (long id in ids)
        {
            var result = (ResMail)await MailClaimAsync(pid, new ReqMailClaim { MailId = id }).ConfigureAwait(false);
            if (result.Code != ErrorCode.Ok) continue;
            claimed++;
            coin += result.Coin;
        }
        return new ResMail
        {
            Code = claimed == 0 && ids.Length > 0 ? ErrorCode.SystemErr : ErrorCode.Ok,
            ClaimedCount = claimed, ClaimedCoin = coin,
            Message = claimed == ids.Length ? "" : $"未领取 {ids.Length - claimed} 封"
        };
    }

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
