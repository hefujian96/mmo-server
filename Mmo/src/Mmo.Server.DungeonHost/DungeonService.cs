using System;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.DungeonHost;

/// <summary>
/// Dungeon 服务：**副本（实例分配 + 日限 + 结算）**（端口 7213）。
///
/// <para>
/// P2 的实例模型：**预声明的副本地图线**。SceneHost 用 <c>MMO_SCENE_LINES=1:0,2:0</c> 托管两张图，
/// 副本玩家进本时走**原有进图流程**（网关 → Line 按 mapId 分配线路），
/// 所以这里不需要碰 Scene/Line：Dungeon 只决定"能不能进、进哪张图、打完给什么"。
/// </para>
///
/// <para>
/// 下一步（真·按队伍开实例）需要 Scene 支持动态 lane：SceneHost 里 CreateInstance/
/// DestroyInstance + 空实例回收，那时 Dungeon 只多一个"申请实例"的 RPC。
/// </para>
/// </summary>
public sealed class DungeonService : IDisposable
{
    private readonly DungeonConfig _cfg;
    private readonly DungeonDb _db;
    private readonly RpcServer _rpc;

    private long _enters;
    private long _settles;
    private long _dbFail;
    private long _rewardFail;

    public DungeonService(string connectionString, int port, DungeonConfig cfg)
    {
        _cfg = cfg ?? new DungeonConfig();
        _db = new DungeonDb(connectionString);
        _rpc = new RpcServer("dungeon", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose()
    {
        _rpc.Dispose();
        _db.Dispose();
    }

    public string Stats =>
        $"enters={Interlocked.Read(ref _enters)} settles={Interlocked.Read(ref _settles)} " +
        $"dbFail={Interlocked.Read(ref _dbFail)} rewardFail={Interlocked.Read(ref _rewardFail)} dungeons={_cfg.Dungeons.Count}";

    private void Register()
    {
        _rpc.Register(RpcMethod.DungeonList, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            return Ok(_cfg.ToRes(id => _db.Progress(pid, id)));
        });

        _rpc.Register(RpcMethod.DungeonEnter, env => HandleEnterAsync(env));
        _rpc.Register(RpcMethod.DungeonSettle, env => HandleSettleAsync(env));
    }

    /// <summary>进入：校验等级/日限 → 扣次数 → 回地图 id（客户端随后走正常进图）。</summary>
    private async Task<RpcEnvelope> HandleEnterAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        var req = RpcCodec.Deserialize<ReqDungeonEnter>(env.Payload);

        var d = _cfg.Find(req.DungeonId);
        if (d == null) return Ok(new ResDungeonEnter { Code = ErrorCode.NotFound, Message = "副本不存在" });

        // 等级校验：等级来自 Base（Base 是角色属性唯一来源）
        try
        {
            var stEnv = await RpcClient.For("base")
                .CallAsync(RpcMethod.PlayerStats, new RpcPlayerStatsReq { PlayerId = pid },
                           opId: RpcCodec.MakeOpId(pid, 0, ""))
                .ConfigureAwait(false);

            if (stEnv?.Payload != null)
            {
                var st = RpcCodec.Deserialize<RpcPlayerStatsResp>(stEnv.Payload);
                if (st.Code == ErrorCode.Ok && st.Level < d.MinLevel)
                    return Ok(new ResDungeonEnter { Code = ErrorCode.InvalidParam, Message = $"需要 {d.MinLevel} 级" });
            }
        }
        catch (Exception ex) { Log.Warn($"[dungeon] 查等级失败 pid={pid}: {ex.Message}"); }

        if (!_db.TryConsumeEntry(pid, d.Id, d.DailyLimit))
        {
            var (used, _) = _db.Progress(pid, d.Id);
            return Ok(new ResDungeonEnter
            {
                Code = ErrorCode.InvalidParam,
                Message = $"今日次数已用完（{used}/{d.DailyLimit}）",
                UsedToday = used,
                Remaining = 0,
            });
        }

        var (usedNow, _) = _db.Progress(pid, d.Id);
        Interlocked.Increment(ref _enters);

        return Ok(new ResDungeonEnter
        {
            Code = ErrorCode.Ok,
            DungeonId = d.Id,
            MapId = d.MapId,
            UsedToday = usedNow,
            Remaining = Math.Max(0, d.DailyLimit - usedNow),
        });
    }

    /// <summary>结算：必须"进过且没结算过"，奖励走 Base（金币 + 经验）。</summary>
    private async Task<RpcEnvelope> HandleSettleAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        string trace = RpcCodec.TraceOf(env.OpId);
        var req = RpcCodec.Deserialize<ReqDungeonSettle>(env.Payload);

        var d = _cfg.Find(req.DungeonId);
        if (d == null) return Ok(new ResDungeonSettle { Code = ErrorCode.NotFound, Message = "副本不存在" });

        if (!_db.TrySettle(pid, d.Id))
        {
            Interlocked.Increment(ref _dbFail);
            return Ok(new ResDungeonSettle { Code = ErrorCode.InvalidState, Message = "没有可结算的副本进度" });
        }

        string opId = RpcCodec.MakeOpId(pid, 0, trace ?? "");

        // 发奖：任一失败就**回滚 settled**，玩家可以重试（否则这次副本次数白进）
        bool rewardOk = true;

        if (d.RewardCoin > 0)
        {
            try
            {
                var envCoin = await RpcClient.For("base")
                    .CallAsync(RpcMethod.AddCoin, new RpcAddCoinReq { Delta = d.RewardCoin, Reason = "dungeon_clear" }, opId: opId)
                    .ConfigureAwait(false);

                int code = envCoin?.Payload != null ? RpcCodec.Deserialize<RpcAck>(envCoin.Payload).Code : ErrorCode.SystemErr;
                if (code != ErrorCode.Ok) rewardOk = false;
            }
            catch (Exception ex) { Log.Warn($"[dungeon] 发金币失败 pid={pid}: {ex.Message}"); rewardOk = false; }
        }

        if (rewardOk && d.RewardExp > 0)
        {
            try
            {
                var envExp = await RpcClient.For("base")
                    .CallAsync(RpcMethod.GainExp, new RpcGainExpReq { Exp = (int)d.RewardExp }, opId: opId)
                    .ConfigureAwait(false);

                int expCode = envExp?.Payload != null ? RpcCodec.Deserialize<RpcAck>(envExp.Payload).Code : ErrorCode.SystemErr;
                if (expCode != ErrorCode.Ok) rewardOk = false;
            }
            catch (Exception ex) { Log.Warn($"[dungeon] 发经验失败 pid={pid}: {ex.Message}"); rewardOk = false; }
        }

        if (!rewardOk)
        {
            if (!_db.TryUnsettle(pid, d.Id)) Interlocked.Increment(ref _dbFail);
            Interlocked.Increment(ref _rewardFail);

            Log.Error($"[dungeon] 结算发奖失败，已回滚 settled pid={pid} dungeon={d.Id} —— 玩家可重试");
            return Ok(new ResDungeonSettle { Code = ErrorCode.SystemErr, Message = "发奖失败，请重试" });
        }

        Interlocked.Increment(ref _settles);

        return Ok(new ResDungeonSettle
        {
            Code = ErrorCode.Ok,
            RewardCoin = d.RewardCoin,
            RewardExp = d.RewardExp,
            Message = $"副本 {d.Name} 通关",
        });
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}
