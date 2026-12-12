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
/// **解锁必须消耗券**：券在 Base 背包里 → 调 Base `Destroy` 扣掉 → 再写 `player_life`。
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
    private long _compensations;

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
        $"dbFail={Interlocked.Read(ref _dbFail)} comp={Interlocked.Read(ref _compensations)} items={_cfg.Items.Count}";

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

    /// <summary>解锁：背包里必须有 1 张对应券；先扣券（Base），再写库。</summary>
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

        if (owned.Contains((req.Kind, req.ItemId)))
        {
            var already = _cfg.ToRes(owned, equipped);
            already.Code = ErrorCode.InvalidState;
            already.Message = "已经拥有";
            return Ok(already);
        }

        // 找背包里的券（Base 是背包的唯一写入方，只能查+让它扣）
        long ticketInstance = 0;
        try
        {
            var bagEnv = await RpcClient.For("base")
                .CallAsync(RpcMethod.Backpack, new ReqPullBackpack(), opId: RpcCodec.MakeOpId(pid, 0, ""))
                .ConfigureAwait(false);

            if (bagEnv?.Payload != null)
            {
                var bag = RpcCodec.Deserialize<ResBackpack>(bagEnv.Payload);
                foreach (var it in bag.Items ?? Array.Empty<ItemSlot>())
                {
                    if (it.Tid != entry.TicketTid || it.EquipSlot != 0) continue;
                    ticketInstance = it.InstanceId;
                    break;
                }
            }
        }
        catch (Exception ex) { Log.Warn($"[life] 查背包失败 pid={pid}: {ex.Message}"); }

        if (ticketInstance == 0)
            return Ok(new ResLife { Code = ErrorCode.NotEnoughItem, Message = $"缺少解锁券（{entry.TicketTid}）" });

        // 扣券
        try
        {
            var delEnv = await RpcClient.For("base")
                .CallAsync(RpcMethod.DestroyItem, new ReqDestroyItem { InstanceId = ticketInstance, Num = 1 },
                           opId: RpcCodec.MakeOpId(pid, 0, trace ?? ""))
                .ConfigureAwait(false);

            int code = delEnv?.Code == 0 && delEnv.Payload != null ? RpcCodec.Deserialize<ResDestroyItem>(delEnv.Payload).Code : ErrorCode.SystemErr;
            if (code != ErrorCode.Ok)
                return Ok(new ResLife { Code = code, Message = "扣券失败" });
        }
        catch (Exception ex)
        {
            Log.Warn($"[life] 扣券失败 pid={pid}: {ex.Message}");
            return Ok(new ResLife { Code = ErrorCode.SystemErr, Message = "扣券失败" });
        }

        // 券已经扣掉了。从这里开始写库失败必须**把券退回去**，否则玩家白丢一张券。
        if (!_db.Add(pid, req.Kind, req.ItemId))
        {
            Interlocked.Increment(ref _dbFail);

            // 先确认是不是"其实已经拥有"（INSERT ... ON DUPLICATE 影响 0 行）
            var owned2 = new HashSet<(int, int)>();
            var equipped2 = new Dictionary<int, int>();
            _db.Load(pid, owned2, equipped2);

            if (owned2.Contains((req.Kind, req.ItemId)))
            {
                var dup = _cfg.ToRes(owned2, equipped2);
                dup.Code = ErrorCode.InvalidState;
                dup.Message = "已经拥有";
                return Ok(dup);
            }

            await RefundTicketAsync(pid, entry.TicketTid, trace).ConfigureAwait(false);

            return Ok(new ResLife { Code = ErrorCode.SystemErr, Message = "解锁失败，券已退回" });
        }

        owned.Add((req.Kind, req.ItemId));
        _db.Load(pid, owned, equipped);

        Interlocked.Increment(ref _unlocks);

        var view = _cfg.ToRes(owned, equipped);
        view.Message = "解锁成功";
        return Ok(view);
    }

    /// <summary>补偿：把解锁券退回（失败要记 Error，等于玩家丢券）。</summary>
    private async Task RefundTicketAsync(long pid, int ticketTid, string trace)
    {
        try
        {
            var resp = await RpcClient.For("base")
                .PostAsync(RpcMethod.AddItem,
                           new RpcAddItemReq { Tid = ticketTid, Num = 1, Reason = "life_unlock_refund" },
                           opId: RpcCodec.MakeOpId(pid, 0, trace ?? ""))
                .ConfigureAwait(false);

            if (resp)
            {
                Interlocked.Increment(ref _compensations);
                Log.Warn($"[life] 补偿退回解锁券 pid={pid} ticket={ticketTid}");
            }
            else
            {
                Log.Error($"[life] 补偿失败！pid={pid} ticket={ticketTid} —— 需要人工补发");
            }
        }
        catch (Exception ex)
        {
            Log.Error($"[life] 补偿异常 pid={pid} ticket={ticketTid}", ex);
        }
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
