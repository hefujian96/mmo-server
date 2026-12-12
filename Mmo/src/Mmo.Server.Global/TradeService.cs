using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Redis;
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
    private const int TaxPercent = 5;

    /// <summary>竞拍默认时长（秒）。</summary>
    private const int DefaultBidSeconds = 600;

    /// <summary>每次加价幅度（当前价的百分比，至少 1 金币）。</summary>
    private const int BidIncrementPercent = 5;

    private readonly Dictionary<long, Auction> _auctions = new();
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
                    bool expired = m.ExpireAt > 0 && m.ExpireAt < now;
                    bool claimedLongAgo = m.Status == 2 && m.CreatedAt > 0 && m.CreatedAt < now - 7 * 86400;
                    if (!expired && !claimedLongAgo) continue;
                    deadMails.Add(kv.Key);
                }

                for (int i = 0; i < deadMails.Count; i++) _mails.Remove(deadMails[i]);

                // ---- ② 拍卖：一口价过期下架 / 竞拍到点结算 ----
                var changed = new List<Auction>();
                var newMails = new List<Mail>();

                foreach (var a in _auctions.Values)
                {
                    if (a.Status != 0 || a.ExpireAt <= 0 || a.ExpireAt >= now) continue;

                    if (a.Mode == 0)
                    {
                        a.Status = 3;              // 一口价过期下架
                        changed.Add(a.Clone());
                        continue;
                    }

                    if (a.CurBidder > 0)
                    {
                        long income = a.CurBid - a.CurBid * TaxPercent / 100;

                        var toSeller = NewMail(a.SellerPid, 0, "竞拍成交",
                            $"你的物品以 {a.CurBid} 金币成交", income, 0, 0, 0);
                        var toBuyer = NewMail(a.CurBidder, a.SellerPid, "竞拍得标",
                            $"你以 {a.CurBid} 金币竞得物品", 0, a.Tid, a.Num, a.InstanceId);

                        _mails[toSeller.Id] = toSeller;
                        _mails[toBuyer.Id] = toBuyer;
                        newMails.Add(toSeller);
                        newMails.Add(toBuyer);

                        Log.Info($"[trade] 竞拍结算 auction={a.Id} winner={a.CurBidder} price={a.CurBid} tax={a.CurBid - income}");
                    }
                    else
                    {
                        var back = NewMail(a.SellerPid, 0, "竞拍流拍", "没有出价，物品已退回", 0, a.Tid, a.Num, a.InstanceId);
                        _mails[back.Id] = back;
                        newMails.Add(back);

                        Log.Info($"[trade] 竞拍流拍 auction={a.Id}");
                    }

                    a.Status = 1;                  // 成交（有出价）或流拍（无出价）都退出在售
                    changed.Add(a.Clone());
                }

                return (deadMails, changed, newMails);
            }).ConfigureAwait(false);

            for (int i = 0; i < result.changed.Count; i++) SaveAuctionTracked(result.changed[i]);
            for (int i = 0; i < result.newMails.Count; i++) SaveMailTracked(result.newMails[i]);

            if (result.deadMails.Count > 0)
                Log.Info($"[trade] 清理过期邮件 {result.deadMails.Count} 条（内存）");
        }
        catch (Exception ex)
        {
            Log.Error("[trade] 定时清理/竞拍结算失败", ex);
        }
    }

    private async Task<IMessage> RunStateAsync(Func<(IMessage resp, List<Action> io)> fn)
    {
        var (resp, io) = await _state.RunAsync(fn).ConfigureAwait(false);

        for (int i = 0; i < io.Count; i++)
        {
            try { io[i](); }
            catch (Exception ex) { Log.Error("[trade] 落库失败", ex); }
        }

        return resp;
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

    /// <summary>写拍卖（失败计数，不静默）。</summary>
    private void SaveAuctionTracked(Auction a)
    {
        if (!_db.SaveAuction(a)) Interlocked.Increment(ref _dbFail);
    }

    /// <summary>写邮件（失败计数，不静默）。</summary>
    private void SaveMailTracked(Mail m)
    {
        if (!_db.SaveMail(m)) Interlocked.Increment(ref _dbFail);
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
                .Where(a => a.Status == 0 && a.ExpireAt > now)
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

                _auctions[a.Id] = a;
                Interlocked.Increment(ref _auctionOps);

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

            await _state.RunAsync(() => _auctions.Remove(auction.Id)).ConfigureAwait(false);
            await RefundEscrowAsync(pid, escrowTid, escrowNum, "拍卖落库失败").ConfigureAwait(false);

            return new ResAuction { Code = ErrorCode.SystemErr, Message = "上架失败，物品已退回" };
        }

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

        int code = resp?.Payload != null ? RpcCodec.Deserialize<RpcAck>(resp.Payload).Code : ErrorCode.SystemErr;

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

            if (a.Status != 0) return new BidPlan { Code = ErrorCode.AuctionSold, Message = "已结束" };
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
            if (!_auctions.TryGetValue(req.AuctionId, out var a) || a.Status != 0 || a.Mode != 1)
                return new BidApply { Ok = false, Code = ErrorCode.AuctionSold, Message = "已结束" };

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (a.ExpireAt <= now)
                return new BidApply { Ok = false, Code = ErrorCode.AuctionSold, Message = "已结束" };

            if (req.Price < MinNextBid(a))
                return new BidApply { Ok = false, Code = ErrorCode.InvalidParam, Message = "出价被抢先，请刷新" };

            long prevBidder = a.CurBidder, prevBid = a.CurBid;

            a.CurBid = req.Price;
            a.CurBidder = pid;
            a.BidCount++;

            bool buyout = a.BuyoutPrice > 0 && req.Price >= a.BuyoutPrice;
            Mail[] mails = null;

            if (buyout)
            {
                long income = a.CurBid - a.CurBid * TaxPercent / 100;

                var toSeller = NewMail(a.SellerPid, 0, "竞拍成交",
                    $"你的物品以 {a.CurBid} 金币成交（一口价）", income, 0, 0, 0);
                var toBuyer = NewMail(pid, a.SellerPid, "竞拍得标",
                    $"你以 {a.CurBid} 金币竞得物品", 0, a.Tid, a.Num, a.InstanceId);

                _mails[toSeller.Id] = toSeller;
                _mails[toBuyer.Id] = toBuyer;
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
        if (!_db.SaveAuction(apply.Snapshot)) Interlocked.Increment(ref _dbFail);

        if (apply.Mails != null)
            for (int i = 0; i < apply.Mails.Length; i++) SaveMailTracked(apply.Mails[i]);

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
        => env?.Payload != null && RpcCodec.Deserialize<RpcAck>(env.Payload).Code == ErrorCode.Ok;

    private async Task<IMessage> AuctionBuyAsync(long pid, ReqAuctionBuy req)
    {
        // 分布式锁：多实例部署时防止同一件被并发买走。
        // Redis 不可用时 RedisLock 降级为"直接放行"，靠下面的状态检查兜底。
        string lockToken = RedisLock.Acquire($"auction:{req.AuctionId}", TimeSpan.FromSeconds(5));
        if (lockToken == null)
            return new ResAuction { Code = ErrorCode.AuctionSold, Message = "正在被其他玩家购买" };

        try
        {
            return await RunStateAsync(() =>
            {
                var io = new List<Action>();

                if (!_auctions.TryGetValue(req.AuctionId, out var a))
                    return ((IMessage)new ResAuction { Code = ErrorCode.NotFound }, io);

                if (a.Status != 0) return ((IMessage)new ResAuction { Code = ErrorCode.AuctionSold }, io);
                if (a.SellerPid == pid)
                    return ((IMessage)new ResAuction { Code = ErrorCode.InvalidParam, Message = "不能买自己的" }, io);

                a.Status = 1;
                io.Add(() => SaveAuctionTracked(a.Clone()));

                long income = a.Price - a.Price * TaxPercent / 100;

                var mail1 = NewMail(a.SellerPid, 0, "拍卖成交", "你的物品已售出", income, 0, 0, 0);
                var mail2 = NewMail(pid, a.SellerPid, "拍卖购得", $"你买下了 {a.Price} 金币的物品",
                                    0, a.Tid, a.Num, a.InstanceId);

                var c1 = mail1.Clone();
                var c2 = mail2.Clone();
                io.Add(() => SaveMailTracked(c1));
                io.Add(() => SaveMailTracked(c2));

            Interlocked.Increment(ref _auctionOps);

                Log.Info($"[trade] auction {a.Id} sold: seller={a.SellerPid} buyer={pid} price={a.Price} tax={a.Price - income}");

                return ((IMessage)new ResAuction { Code = 0, AuctionId = a.Id }, io);
            }).ConfigureAwait(false);
        }
        finally
        {
            RedisLock.Release($"auction:{req.AuctionId}", lockToken);
        }
    }

    private Task<IMessage> AuctionCancelAsync(long pid, ReqAuctionCancel req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (!_auctions.TryGetValue(req.AuctionId, out var a))
                return ((IMessage)new ResAuction { Code = ErrorCode.NotFound }, io);

            if (a.SellerPid != pid) return ((IMessage)new ResAuction { Code = ErrorCode.NoPermission }, io);
            if (a.Status != 0) return ((IMessage)new ResAuction { Code = ErrorCode.AuctionSold }, io);

            a.Status = 2;
            io.Add(() => SaveAuctionTracked(a.Clone()));

            // 下架：把托管的东西寄回卖家
            var mail = NewMail(a.SellerPid, 0, "拍卖下架", "物品已退回", 0, a.Tid, a.Num, a.InstanceId);
            var mc = mail.Clone();
            io.Add(() => SaveMailTracked(mc));

            Interlocked.Increment(ref _auctionOps);

            return ((IMessage)new ResAuction { Code = 0, AuctionId = a.Id }, io);
        });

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

    private Task<IMessage> MailSendAsync(long pid, ReqMailSend req)
    {
        if (req.ToPid <= 0)
            return Task.FromResult<IMessage>(new ResMail { Code = ErrorCode.InvalidParam });

        return RunStateAsync(() =>
        {
            var io = new List<Action>();

            var m = NewMail(req.ToPid, pid,
                string.IsNullOrWhiteSpace(req.Title) ? "无标题" : req.Title,
                req.Content ?? "", req.Coin, 0, 0, 0);

            var mc = m.Clone();
            io.Add(() => SaveMailTracked(mc));

            return ((IMessage)new ResMail { Code = 0, MailId = m.Id }, io);
        });
    }

    /// <summary>
    /// 领取单封邮件。顺序：**先发奖（Base 内原子）→ 成功后再标记已领**。
    /// <para>
    /// 之前是"先标记再发奖"，发奖失败就变成"邮件领了但钱没了"。
    /// 现在发奖失败时邮件保持未领，玩家可以直接重试。
    /// </para>
    /// </summary>
    private async Task<IMessage> MailClaimAsync(long pid, ReqMailClaim req)
    {
        // ① actor 内：只读校验（不改状态）
        var plan = await _state.RunAsync(() =>
        {
            if (!_mails.TryGetValue(req.MailId, out var m))
                return new MailClaimPlan { Code = ErrorCode.NotFound };

            if (m.ToPid != pid) return new MailClaimPlan { Code = ErrorCode.NoPermission };
            if (m.Status == 2) return new MailClaimPlan { Code = ErrorCode.MailAlreadyClaimed };

            return new MailClaimPlan { Code = ErrorCode.Ok, MailId = m.Id, Coin = m.Coin, Tid = m.ItemTid, Num = m.ItemNum };
        }).ConfigureAwait(false);

        if (plan.Code != ErrorCode.Ok) return new ResMail { Code = plan.Code };

        // ② actor 外：原子发奖（失败不动邮件状态，可重试）
        if (!await GrantRewardAsync(pid, plan.Coin, plan.Tid, plan.Num, "mail_claim").ConfigureAwait(false))
            return new ResMail { Code = ErrorCode.SystemErr, Message = "领取失败，请重试" };

        // ③ 发奖成功后再标记（再校验一次，防并发重复领取）
        var mark = await _state.RunAsync(() =>
        {
            if (!_mails.TryGetValue(plan.MailId, out var m) || m.ToPid != pid || m.Status == 2)
                return (ok: false, snapshot: (Mail)null);

            m.Status = 2;
            return (ok: true, snapshot: m.Clone());
        }).ConfigureAwait(false);

        if (!mark.ok) return new ResMail { Code = ErrorCode.MailAlreadyClaimed };

        if (!_db.SaveMail(mark.snapshot)) Interlocked.Increment(ref _dbFail);
        Interlocked.Increment(ref _mailOps);

        return new ResMail
        {
            Code = 0,
            MailId = plan.MailId,
            Coin = plan.Coin,
            ItemTid = plan.Tid,
            ItemNum = plan.Num,
        };
    }

    /// <summary>
    /// 一键领取（最多 50 封）：逐封"发奖 → 标记"，单封失败只跳过它，不影响其他邮件。
    /// </summary>
    private async Task<IMessage> MailClaimAllAsync(long pid, ReqMailClaimAll _)
    {
        // ① actor 内：挑出可领的邮件（只读）
        var plans = await _state.RunAsync(() =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var list = new List<MailClaimPlan>();

            foreach (var m in _mails.Values)
            {
                if (list.Count >= 50) break;
                if (m.ToPid != pid) continue;
                if (m.Status == 2) continue;
                if (m.ExpireAt > 0 && m.ExpireAt < now) continue;

                list.Add(new MailClaimPlan { Code = ErrorCode.Ok, MailId = m.Id, Coin = m.Coin, Tid = m.ItemTid, Num = m.ItemNum });
            }

            return list;
        }).ConfigureAwait(false);

        if (plans.Count == 0)
            return new ResMail { Code = ErrorCode.Ok, ClaimedCount = 0, Message = "没有可领取的邮件" };

        // ② 逐封发奖，成功的才标记
        int claimed = 0;
        long claimedCoin = 0;
        int failed = 0;

        foreach (var plan in plans)
        {
            if (!await GrantRewardAsync(pid, plan.Coin, plan.Tid, plan.Num, "mail_claim_all").ConfigureAwait(false))
            {
                failed++;
                continue;
            }

            var mark = await _state.RunAsync(() =>
            {
                if (!_mails.TryGetValue(plan.MailId, out var m) || m.ToPid != pid || m.Status == 2)
                    return (ok: false, snapshot: (Mail)null);

                m.Status = 2;
                return (ok: true, snapshot: m.Clone());
            }).ConfigureAwait(false);

            if (!mark.ok) continue;

            if (!_db.SaveMail(mark.snapshot)) Interlocked.Increment(ref _dbFail);

            claimed++;
            claimedCoin += plan.Coin;
        }

        Interlocked.Add(ref _mailOps, claimed);

        Log.Info($"[trade] 一键领取 pid={pid} 领了={claimed} 金币={claimedCoin} 失败={failed}");

        return new ResMail
        {
            Code = ErrorCode.Ok,
            ClaimedCount = claimed,
            ClaimedCoin = claimedCoin,
            Message = failed > 0 ? $"部分邮件领取失败（{failed} 封），可重试" : "",
        };
    }

    /// <summary>原子发奖（Base 内金币+物品一次完成）。失败返回 false，调用方保持未领状态可重试。</summary>
    private static async Task<bool> GrantRewardAsync(long pid, long coin, int tid, int num, string reason)
    {
        if (coin == 0 && (tid <= 0 || num <= 0)) return true;

        var env = await CallBaseAsync(RpcMethod.GrantReward,
            new RpcGrantRewardReq { Coin = coin, Tid = tid, Num = num, Reason = reason }, pid).ConfigureAwait(false);

        int code = env?.Payload != null ? RpcCodec.Deserialize<RpcAck>(env.Payload).Code : ErrorCode.SystemErr;

        if (code == ErrorCode.Ok) return true;

        Log.Error($"[trade] 发奖失败 pid={pid} coin={coin} tid={tid} x{num} code={code}");
        return false;
    }

    /// <summary>领取计划（actor 内产出、actor 外执行）。</summary>
    private sealed class MailClaimPlan
    {
        public int Code;
        public long MailId;
        public long Coin;
        public int Tid;
        public int Num;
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

        _mails[m.Id] = m;
        return m;
    }
}