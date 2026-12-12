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
/// **资产操作只走 Base**：扣钱/发货都是 Base 的 RPC（Base 是资产的唯一写入方），
/// 失败要退款 —— 这条和 Trade 的托管是同一个原则。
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
    private long _refunds;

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
        $"dbFail={Interlocked.Read(ref _dbFail)} refunds={Interlocked.Read(ref _refunds)} " +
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

        // ① 限购：先查今天已买（一次 DB，不在锁内）
        if (entry.DailyLimit > 0)
        {
            int bought = _db.BoughtToday(pid, entry.Tid);
            if (bought + buyNum > entry.DailyLimit)
            {
                return Ok(new ResShopBuy
                {
                    Code = ErrorCode.InvalidParam,
                    Tid = entry.Tid,
                    Message = $"超过每日限购（{bought}/{entry.DailyLimit}）",
                });
            }
        }

        long cost = (long)entry.Price * buyNum;
        int giveNum = entry.Num * buyNum;
        string opId = RpcCodec.MakeOpId(pid, 0, trace ?? "");

        // ② 扣钱（Base 是资产唯一写入方；余额不足 Base 会返回 NotEnoughCoin）
        int payCode;
        try
        {
            var payEnv = await RpcClient.For("base")
                .CallAsync(RpcMethod.AddCoin, new RpcAddCoinReq { Delta = -cost, Reason = "shop_buy" }, opId: opId)
                .ConfigureAwait(false);

            payCode = payEnv?.Payload != null
                ? RpcCodec.Deserialize<RpcAck>(payEnv.Payload).Code
                : ErrorCode.SystemErr;
        }
        catch (Exception ex)
        {
            Log.Warn($"[shop] 扣钱失败 pid={pid}: {ex.Message}");
            return Ok(new ResShopBuy { Code = ErrorCode.SystemErr, Message = "支付失败" });
        }

        if (payCode != ErrorCode.Ok)
            return Ok(new ResShopBuy { Code = payCode, Tid = entry.Tid, Cost = cost, Message = "金币不足" });

        // ③ 发货；失败必须退款
        int giveCode;
        try
        {
            var giveEnv = await RpcClient.For("base")
                .CallAsync(RpcMethod.AddItem, new RpcAddItemReq { Tid = entry.Tid, Num = giveNum, Reason = "shop_buy" }, opId: opId)
                .ConfigureAwait(false);

            giveCode = giveEnv?.Payload != null
                ? RpcCodec.Deserialize<RpcAck>(giveEnv.Payload).Code
                : ErrorCode.SystemErr;
        }
        catch (Exception ex)
        {
            Log.Warn($"[shop] 发货失败 pid={pid}: {ex.Message}");
            giveCode = ErrorCode.SystemErr;
        }

        if (giveCode != ErrorCode.Ok)
        {
            try
            {
                await RpcClient.For("base")
                    .CallAsync(RpcMethod.AddCoin, new RpcAddCoinReq { Delta = cost, Reason = "shop_refund" }, opId: opId)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) { Log.Error($"[shop] 退款失败 pid={pid} cost={cost}", ex); }

            Interlocked.Increment(ref _refunds);

            return Ok(new ResShopBuy { Code = giveCode, Tid = entry.Tid, Cost = cost, Message = "背包已满，已退款" });
        }

        // ④ 记账（订单失败不影响玩家，但要计数）
        // ④ 记账：失败重试一次；仍失败就记 Error（有货无账，只能靠对账补录）
        if (!_db.AddOrder(pid, entry.Tid, buyNum, cost, trace) &&
            !_db.AddOrder(pid, entry.Tid, buyNum, cost, trace))
        {
            Interlocked.Increment(ref _dbFail);
            Log.Error($"[shop] 订单落库失败（已重试）pid={pid} tid={entry.Tid} num={buyNum} cost={cost} trace={trace} —— 需对账补录");
        }

        Interlocked.Increment(ref _orders);
        Interlocked.Add(ref _coinsSpent, cost);

        long coin = 0;
        try
        {
            var bagEnv = await RpcClient.For("base")
                .CallAsync(RpcMethod.Backpack, new ReqPullBackpack(), opId: RpcCodec.MakeOpId(pid, 0, "") /* 读操作不能带 trace，避免命中缓存 */)
                .ConfigureAwait(false);

            if (bagEnv?.Payload != null) coin = RpcCodec.Deserialize<ResBackpack>(bagEnv.Payload).Coin;
        }
        catch { }

        return Ok(new ResShopBuy
        {
            Code = ErrorCode.Ok,
            Tid = entry.Tid,
            Num = giveNum,
            Cost = cost,
            Coin = coin,
        });
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}
