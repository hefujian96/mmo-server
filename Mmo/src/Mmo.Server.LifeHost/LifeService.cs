using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.LifeHost;

/// <summary>
/// Life 服务：**时装 / 坐骑 / 宠物 / 图鉴**（端口 7211）。
///
/// <para>
/// 为什么独立（服务划分判据）：
/// ① 数据量大、变更低频（玩家换一次外观可能一星期才一次）；
/// ② 它要给 **Scene 广播"外观变了"**，但不需要参与帧循环；
/// ③ 后续家园/收集/图鉴都往这里长，塞进 Base 会把"数据服务"撑爆。
/// </para>
///
/// <para>
/// Base 按配置扣券，Data 将扣券和 player_life 权益放在同一事务。
/// Life 自己不碰资产（和 Trade/Shop 同一条原则）。
/// </para>
/// </summary>
public sealed class LifeService : IDisposable
{
    private readonly LifeConfig _cfg;
    private readonly LifeDb _db;
    private readonly RpcServer _rpc;

    private long _unlocks;
    private long _equips;
    private long _dbFail;

    public LifeService(string connectionString, int port, LifeConfig cfg)
    {
        _cfg = cfg ?? new LifeConfig();
        _db = new LifeDb(connectionString);
        _rpc = new RpcServer("life", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose()
    {
        _rpc.Dispose();
        _db.Dispose();
    }

    public string Stats =>
        $"unlocks={Interlocked.Read(ref _unlocks)} equips={Interlocked.Read(ref _equips)} " +
        $"dbFail={Interlocked.Read(ref _dbFail)} items={_cfg.Items.Count}";

    // =================================================================
    //  RPC
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.LifeInfo, env => HandleInfo(env));
        _rpc.Register(RpcMethod.LifeUnlock, env => HandleUnlockAsync(env));
        _rpc.Register(RpcMethod.LifeEquip, env => HandleEquipAsync(env));
    }

    private RpcEnvelope HandleInfo(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);

        var owned = new HashSet<(int, int)>();
        var equipped = new Dictionary<int, int>();
        _db.Load(pid, owned, equipped);

        return Ok(_cfg.ToRes(owned, equipped));
    }

    /// <summary>解锁：扣券、流水和权益同单提交，超时使用原订单号查证。</summary>
    private async Task<RpcEnvelope> HandleUnlockAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        string trace = RpcCodec.TraceOf(env.OpId);
        var req = RpcCodec.Deserialize<ReqLifeUnlock>(env.Payload);

        var entry = _cfg.Find(req.Kind, req.ItemId);
        if (entry == null) return Ok(new ResLife { Code = ErrorCode.NotFound, Message = "条目不存在" });

        var owned = new HashSet<(int, int)>();
        var equipped = new Dictionary<int, int>();
        _db.Load(pid, owned, equipped);

        if (string.IsNullOrEmpty(req.OrderId) && owned.Contains((req.Kind, req.ItemId)))
        {
            var already = _cfg.ToRes(owned, equipped);
            already.Code = ErrorCode.InvalidState;
            already.Message = "已经拥有";
            return Ok(already);
        }

        string orderId = string.IsNullOrEmpty(req.OrderId) ? Guid.NewGuid().ToString("N") : req.OrderId;
        if (orderId.Length > 59 || !AssetMethods.ValidId(orderId))
            return Ok(new ResLife { Code = ErrorCode.InvalidParam, Message = "无效订单号" });
        string id = "life-" + orderId;
        var ticket = new RpcRedeemTicket { Kind = req.Kind, ItemId = req.ItemId, TicketTid = entry.TicketTid };
        var op = RpcCodec.MakeOpId(pid, 0, trace);
        var client = RpcClient.For("base");
        long deadline = Environment.TickCount64 + 2800;
        var result = await client.SubmitAsync(RpcMethod.RedeemTicket, ticket, op, id, false, 2000);
        int remaining = (int)(deadline - Environment.TickCount64);
        if (result.Code >= 500 && remaining > 0)
            result = await client.SubmitAsync(RpcMethod.RedeemTicket, ticket, op, id, true, remaining);
        if (result.Code != 0)
        {
            Interlocked.Increment(ref _dbFail);
            Log.Warn($"[life] 解锁待核对 pid={pid} cmd={id} rpc={result.Code}");
            return Ok(new ResLife { Code = result.Code == 409 ? ErrorCode.InvalidParam : ErrorCode.SystemErr,
                Message = result.Code == 409 ? "订单参数冲突" : "解锁待确认，请刷新" });
        }
        int code = RpcCodec.Deserialize<RpcAck>(result.Payload).Code;
        if (code != 0)
            return Ok(new ResLife { Code = code, Message = code switch
            {
                ErrorCode.InvalidState => "已经拥有",
                ErrorCode.NotEnoughItem => $"缺少解锁券（{entry.TicketTid}）",
                _ => "解锁失败"
            } });

        owned.Add((req.Kind, req.ItemId));
        _db.Load(pid, owned, equipped);

        Interlocked.Increment(ref _unlocks);

        var view = _cfg.ToRes(owned, equipped);
        view.Message = "解锁成功";
        return Ok(view);
    }

    /// <summary>装备：必须已拥有；成功后通过 Chat 推送总线通知自己"外观变了"。</summary>
    private async Task<RpcEnvelope> HandleEquipAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        var req = RpcCodec.Deserialize<ReqLifeEquip>(env.Payload);

        var entry = _cfg.Find(req.Kind, req.ItemId);
        if (entry == null) return Ok(new ResLife { Code = ErrorCode.NotFound, Message = "条目不存在" });

        var owned = new HashSet<(int, int)>();
        var equipped = new Dictionary<int, int>();
        _db.Load(pid, owned, equipped);

        if (!owned.Contains((req.Kind, req.ItemId)))
            return Ok(new ResLife { Code = ErrorCode.NotFound, Message = "还没有这个条目" });

        if (!_db.Equip(pid, req.Kind, req.ItemId))
        {
            Interlocked.Increment(ref _dbFail);
            return Ok(new ResLife { Code = ErrorCode.SystemErr, Message = "装备失败" });
        }

        equipped[req.Kind] = req.ItemId;
        Interlocked.Increment(ref _equips);

        NotifyAppearance(pid, req.Kind, req.ItemId);

        var view = _cfg.ToRes(owned, equipped);
        view.Message = "已装备";
        return Ok(view);
    }

    /// <summary>换外观后通知自己（Scene 广播留到 P2，这里先复用推送总线）。</summary>
    private static void NotifyAppearance(long pid, int kind, int itemId)
    {
        try
        {
            var body = RpcCodec.Serialize(new ResNotify
            {
                Kind = NotifyKind.AppearanceChanged,
                Text = "外观已更新",
                Arg1 = kind,
                Arg2 = itemId,
            });

            _ = RpcClient.For("chat").PostAsync(RpcMethod.ChatPush, new RpcChatPush
            {
                PlayerId = pid,
                MsgId = Msg.ResNotify,
                Body = body,
            });
        }
        catch (Exception ex) { Log.Debug($"[life] 外观通知失败 pid={pid}: {ex.Message}"); }
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}
