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
/// 扣款和发货通过一次 Base 调用提交，订单由 Shop 单独记录。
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

        // 一笔资产命令。超时无法确定提交结果，禁止另发退款或重试扣款。
        int code;
        try
        {
            var result = await RpcClient.For("base").CallAsync(RpcMethod.GrantReward,
                new RpcGrantRewardReq { Coin = -cost, Tid = entry.Tid, Num = giveNum, Reason = "shop_buy" },
                idempotent: false, opId: opId).ConfigureAwait(false);
            code = result?.Code == 0 && result.Payload != null
                ? RpcCodec.Deserialize<RpcAck>(result.Payload).Code : ErrorCode.SystemErr;
        }
        catch (Exception ex)
        {
            Log.Warn($"[shop] 购买未确认 pid={pid} trace={trace}: {ex.Message}");
            code = ErrorCode.SystemErr;
        }
        if (code != ErrorCode.Ok)
        {
            string message = code switch
            {
                ErrorCode.NotEnoughCoin => "金币不足",
                ErrorCode.BagFull => "背包已满",
                _ => "购买结果未确认，请核对背包"
            };
            return Ok(new ResShopBuy { Code = code, Tid = entry.Tid, Cost = cost, Message = message });
        }

        // 订单仍由 Shop 记录，失败重试一次并报警。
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
