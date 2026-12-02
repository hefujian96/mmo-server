using System;
using System.Collections.Generic;
using System.Linq;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Redis;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

/// <summary>
/// Trade 服务（M4/M5）：**拍卖行 + 邮件**。
/// <para>
/// 独立进程，RPC 服务名 <c>trade</c>。
/// </para>
/// <para>
/// **托管语义**：上架时 Base 已把物品从卖家背包扣走；
/// 成交后给卖家寄钱（扣 5% 税）、给买家寄物品；下架把物品寄回卖家。
/// Trade 自己不碰资产——发钱发物都是调 Base 的 RPC。
/// </para>
/// </summary>
public sealed class TradeService : IDisposable
{
    private const int TaxPercent = 5;

    private readonly object _lock = new();

    private readonly Dictionary<long, Auction> _auctions = new();
    private readonly Dictionary<long, Mail> _mails = new();

    private long _nextAuctionId = 1;
    private long _nextMailId = 1;

    private readonly GlobalDb _db;
    private readonly RpcServer _rpc;

    public TradeService(string connectionString, int port)
    {
        _db = new GlobalDb(connectionString);
        _rpc = new RpcServer("trade", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose() => _rpc.Dispose();

    // =================================================================
    //  注册
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.AuctionList, env => GlobalRpc.Handle<ReqAuctionList>(env, AuctionList));
        _rpc.Register(RpcMethod.AuctionSell, env => GlobalRpc.Handle<ReqAuctionSell>(env, AuctionSell));
        _rpc.Register(RpcMethod.AuctionBuy, env => GlobalRpc.Handle<ReqAuctionBuy>(env, AuctionBuy));
        _rpc.Register(RpcMethod.AuctionCancel, env => GlobalRpc.Handle<ReqAuctionCancel>(env, AuctionCancel));

        _rpc.Register(RpcMethod.MailList, env => GlobalRpc.Handle<ReqMailList>(env, MailList));
        _rpc.Register(RpcMethod.MailSend, env => GlobalRpc.Handle<ReqMailSend>(env, MailSend));
        _rpc.Register(RpcMethod.MailClaim, env => GlobalRpc.Handle<ReqMailClaim>(env, MailClaim));
    }

    // =================================================================
    //  调 Base（Trade 不碰资产）
    // =================================================================

    private static RpcEnvelope CallBase(RpcMethod method, IMessage req, long pid)
    {
        try
        {
            return RpcClient.For("base")
                .CallAsync(method, req, 3000, idempotent: false,
                           opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()))
                .GetAwaiter().GetResult();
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

    private IMessage AuctionList(long pid, ReqAuctionList req)
    {
        int page = req.Page <= 0 ? 1 : req.Page;
        int size = req.PageSize <= 0 ? 20 : Math.Min(req.PageSize, 100);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        lock (_lock)
        {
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
                })
                .ToArray();

            return new ResAuction { Code = 0, Items = list };
        }
    }

    private IMessage AuctionSell(long pid, ReqAuctionSell req)
    {
        if (req.Price <= 0)
            return new ResAuction { Code = ErrorCode.InvalidParam, Message = "价格非法" };

        // 托管：物品从卖家背包原子扣走（在 Base 里完成）
        var escrowResp = CallBase(RpcMethod.EscrowItem, new RpcEscrowReq { InstanceId = req.InstanceId }, pid);
        var escrow = RpcCodec.Deserialize<RpcEscrowResp>(escrowResp.Payload);

        if (escrowResp.Code != 0 || escrow.Code != 0)
        {
            int code = escrow.Code != 0 ? escrow.Code : escrowResp.Code;
            Log.Warn($"[trade] 托管失败 pid={pid} inst={req.InstanceId} code={code}");
            return new ResAuction { Code = code, Message = "上架失败" };
        }

        int escrowTid = escrow.Tid;
        int escrowNum = escrow.Num;

        lock (_lock)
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
                ExpireAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 48 * 3600,
            };

            _auctions[a.Id] = a;
            _db.SaveAuction(a);
            return new ResAuction { Code = 0, AuctionId = a.Id };
        }
    }

    private IMessage AuctionBuy(long pid, ReqAuctionBuy req)
    {
        // 分布式锁：多实例部署时防止同一件被并发买走。
        // Redis 不可用时 RedisLock 降级为"直接放行"，靠下面的状态检查兜底。
        string lockToken = RedisLock.Acquire($"auction:{req.AuctionId}", TimeSpan.FromSeconds(5));
        if (lockToken == null)
            return new ResAuction { Code = ErrorCode.AuctionSold, Message = "正在被其他玩家购买" };

        try
        {
            lock (_lock)
            {
                if (!_auctions.TryGetValue(req.AuctionId, out var a))
                    return new ResAuction { Code = ErrorCode.NotFound };

                if (a.Status != 0) return new ResAuction { Code = ErrorCode.AuctionSold };
                if (a.SellerPid == pid)
                    return new ResAuction { Code = ErrorCode.InvalidParam, Message = "不能买自己的" };

                a.Status = 1;
                _db.SaveAuction(a);

                long income = a.Price - a.Price * TaxPercent / 100;

                SendMailInternal(a.SellerPid, 0, "拍卖成交", "你的物品已售出", income, 0, 0, 0);
                SendMailInternal(pid, a.SellerPid, "拍卖购得", $"你买下了 {a.Price} 金币的物品",
                                 0, a.Tid, a.Num, a.InstanceId);

                Log.Info($"[trade] auction {a.Id} sold: seller={a.SellerPid} buyer={pid} price={a.Price} tax={a.Price - income}");

                return new ResAuction { Code = 0, AuctionId = a.Id };
            }
        }
        finally
        {
            RedisLock.Release($"auction:{req.AuctionId}", lockToken);
        }
    }

    private IMessage AuctionCancel(long pid, ReqAuctionCancel req)
    {
        lock (_lock)
        {
            if (!_auctions.TryGetValue(req.AuctionId, out var a))
                return new ResAuction { Code = ErrorCode.NotFound };

            if (a.SellerPid != pid) return new ResAuction { Code = ErrorCode.NoPermission };
            if (a.Status != 0) return new ResAuction { Code = ErrorCode.AuctionSold };

            a.Status = 2;
            _db.SaveAuction(a);

            // 下架：把托管的东西寄回卖家
            SendMailInternal(a.SellerPid, 0, "拍卖下架", "物品已退回", 0, a.Tid, a.Num, a.InstanceId);

            return new ResAuction { Code = 0, AuctionId = a.Id };
        }
    }

    // =================================================================
    //  邮件
    // =================================================================

    private IMessage MailList(long pid, ReqMailList _)
    {
        lock (_lock)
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
        }
    }

    private IMessage MailSend(long pid, ReqMailSend req)
    {
        if (req.ToPid <= 0) return new ResMail { Code = ErrorCode.InvalidParam };

        lock (_lock)
        {
            long id = SendMailInternal(req.ToPid, pid,
                string.IsNullOrWhiteSpace(req.Title) ? "无标题" : req.Title,
                req.Content ?? "", req.Coin, 0, 0, 0);

            return new ResMail { Code = 0, MailId = id };
        }
    }

    private IMessage MailClaim(long pid, ReqMailClaim req)
    {
        long toPid;
        long coin;
        int itemTid;
        int itemNum;
        long mailId;

        // 先在锁内改状态（防重复领取），再在锁外调 Base 发放资产
        lock (_lock)
        {
            if (!_mails.TryGetValue(req.MailId, out var m)) return new ResMail { Code = ErrorCode.NotFound };
            if (m.ToPid != pid) return new ResMail { Code = ErrorCode.NoPermission };
            if (m.Status == 2) return new ResMail { Code = ErrorCode.MailAlreadyClaimed };

            m.Status = 2;
            _db.SaveMail(m);

            toPid = m.ToPid;
            coin = m.Coin;
            itemTid = m.ItemTid;
            itemNum = m.ItemNum;
            mailId = m.Id;
        }

        // 发放附件：Trade 只负责"发起发放"，真正加资产在 Base
        if (coin > 0)
            CallBase(RpcMethod.AddCoin, new RpcAddCoinReq { Delta = coin, Reason = "mail_claim" }, toPid);

        if (itemTid > 0 && itemNum > 0)
            CallBase(RpcMethod.AddItem,
                new RpcAddItemReq { Tid = itemTid, Num = itemNum, Reason = "mail_claim" }, toPid);

        return new ResMail
        {
            Code = 0,
            MailId = mailId,
            Coin = coin,
            ItemTid = itemTid,
            ItemNum = itemNum,
        };
    }

    /// <summary>内部发信（拍卖成交/下架/系统补偿都走它）。</summary>
    private long SendMailInternal(long toPid, long fromPid, string title, string content,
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
        _db.SaveMail(m);
        return m.Id;
    }
}
