using System;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.ShopHost;

/// <summary>
/// Shop 服务：**商城 / 限购 / 订单**（端口 7210）。
///
/// <para>
/// 为什么从 Base 拆出来（服务划分判据）：
/// ① **碰资产** —— 必须有自己的订单账，才能对账/回滚；
/// ② 有"限购/每日重置"这种**批处理语义**；
/// ③ 后续要接礼包、月卡、充值订单，Base 不适合背这些。
/// </para>
///
/// <para>
/// 扣款和发货通过一次 Base 调用提交，订单与限购也在同一事务内处理。
/// </para>
/// </summary>
public sealed class ShopService : IDisposable
{
    private readonly ShopConfig _cfg;
    private readonly ShopDb _db;
    private readonly RpcServer _rpc;

    private long _orders;
    private long _coinsSpent;
    private long _dbFail;

    public ShopService(string connectionString, int port, ShopConfig cfg)
    {
        _cfg = cfg ?? new ShopConfig();
        _db = new ShopDb(connectionString);
        _rpc = new RpcServer("shop", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose()
    {
        _rpc.Dispose();
        _db.Dispose();
    }

    public string Stats =>
        $"orders={Interlocked.Read(ref _orders)} coinsSpent={Interlocked.Read(ref _coinsSpent)} " +
        $"dbFail={Interlocked.Read(ref _dbFail)} " +
        $"items={_cfg.Items.Count}";

    // =================================================================
    //  RPC
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.ShopList, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var bought = _db.BoughtTodayAll(pid, CollectTids());

            return Ok(_cfg.ToRes(tid => bought.TryGetValue(tid, out int n) ? n : 0));
        });

        _rpc.Register(RpcMethod.ShopBuy, env => HandleBuyAsync(env));
    }

    private System.Collections.Generic.List<int> CollectTids()
    {
        var list = new System.Collections.Generic.List<int>(_cfg.Items.Count);
        foreach (var e in _cfg.All) list.Add(e.Tid);
        return list;
    }

    private async Task<RpcEnvelope> HandleBuyAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        string trace = RpcCodec.TraceOf(env.OpId);
        var req = RpcCodec.Deserialize<ReqShopBuy>(env.Payload);

        var entry = _cfg.Find(req.Tid);
        if (entry == null) return Ok(new ResShopBuy { Code = ErrorCode.NotFound, Message = "商品不存在" });

        int buyNum = req.Num <= 0 ? 1 : Math.Min(req.Num, 99);

        string orderId = string.IsNullOrEmpty(req.OrderId) ? Guid.NewGuid().ToString("N") : req.OrderId;
        if (orderId.Length > 59 || !AssetMethods.ValidId(orderId))
            return Ok(new ResShopBuy { Code = ErrorCode.InvalidParam, Message = "无效订单号" });
        var quote = new RpcShopPurchase
        {
            Tid = entry.Tid, Quantity = buyNum, Price = entry.Price, Units = entry.Num, DailyLimit = entry.DailyLimit
        };
        var op = RpcCodec.MakeOpId(pid, 0, trace);
        var client = RpcClient.For("base");
        string id = "shop-" + orderId;
        long deadline = Environment.TickCount64 + 2800;
        var response = await client.SubmitAsync(RpcMethod.ShopPurchase, quote, op, id, false, 2000);
        if (response.Code >= 500 && deadline > Environment.TickCount64)
            response = await client.SubmitAsync(RpcMethod.ShopPurchase, quote, op, id, true,
                (int)(deadline - Environment.TickCount64));
        if (response.Code != 0)
        {
            Interlocked.Increment(ref _dbFail);
            Log.Warn($"[shop] pid={pid} order={id} rpc={response.Code}");
            return Ok(new ResShopBuy { Code = response.Code == 409 ? ErrorCode.InvalidParam : ErrorCode.SystemErr,
                OrderId = orderId, Tid = entry.Tid, Message = response.Code == 409 ? "订单参数冲突" : "购买待确认，请使用原订单号核对" });
        }
        var receipt = RpcCodec.Deserialize<ResShopBuy>(response.Payload);
        receipt.OrderId = orderId;
        if (receipt.Code == ErrorCode.Ok)
        {
            Interlocked.Increment(ref _orders);
            Interlocked.Add(ref _coinsSpent, receipt.Cost);
        }
        return Ok(receipt);
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}
