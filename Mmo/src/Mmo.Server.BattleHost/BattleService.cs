using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Redis;
using Mmo.Shared.Rpc;
using StackExchange.Redis;

namespace Mmo.Server.BattleHost;

/// <summary>
/// Battle 服务：**异步竞技场**（端口 7212）。
///
/// <para>
/// 为什么先做"异步竞技场"而不是实时 PVP：
/// 实时 PVP 需要 Scene 的副本实例 + 帧同步 + 断线重连，属于 P2 的大工程；
/// 手游竞技场绝大多数是**打对手镜像**（用对手的战力快照结算），
/// 它天然适合独立服务：无帧循环、无状态机、可随时重启扩容。
/// </para>
///
/// <para>
/// 职责边界：Battle 只算"输赢 + 积分 + 段位"，**不碰属性/资产**：
/// 战力来自 Base（PlayerStats），奖励也走 Base（AddCoin）。
/// </para>
/// </summary>
public sealed class BattleService : IDisposable
{
    private const int MaxChallengesPerDay = 10;
    private const int WinDelta = 20;
    private const int LoseDelta = -10;
    private const long WinCoin = 200;
    private const int OpponentCount = 3;

    private readonly BattleDb _db;
    private readonly RpcServer _rpc;

    private long _challenges;
    private long _wins;
    private long _dbFail;
    private long _rewardFail;

    public BattleService(string connectionString, int port)
    {
        _db = new BattleDb(connectionString);
        _rpc = new RpcServer("battle", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose()
    {
        _rpc.Dispose();
        _db.Dispose();
    }

    public string Stats =>
        $"challenges={Interlocked.Read(ref _challenges)} wins={Interlocked.Read(ref _wins)} " +
        $"dbFail={Interlocked.Read(ref _dbFail)} rewardFail={Interlocked.Read(ref _rewardFail)}";

    // =================================================================
    //  RPC
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.ArenaInfo, env => HandleInfoAsync(env));
        _rpc.Register(RpcMethod.ArenaChallenge, env => HandleChallengeAsync(env));
    }

    private async Task<RpcEnvelope> HandleInfoAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);

        var (score, wins, losses) = _db.LoadOrCreate(pid);
        int used = _db.UsedToday(pid);

        var opponents = new List<ArenaOpponent>();
        foreach (var (opid, oscore) in _db.TopByScore(score, OpponentCount + 4))
        {
            if (opid == pid || opponents.Count >= OpponentCount) continue;

            var st = await QueryStatsAsync(opid).ConfigureAwait(false);
            if (st == null) continue;

            opponents.Add(new ArenaOpponent
            {
                PlayerId = opid,
                Name = st.Value.name,
                Level = st.Value.level,
                Power = Power(st.Value.attack, st.Value.defense, st.Value.maxHp, st.Value.level),
                Score = oscore,
            });
        }

        return Ok(new ResArena
        {
            Code = ErrorCode.Ok,
            Score = score,
            MyRank = MyRank(pid),
            Wins = wins,
            Losses = losses,
            ChallengesLeft = Math.Max(0, MaxChallengesPerDay - used),
            Opponents = opponents.ToArray(),
        });
    }

    private async Task<RpcEnvelope> HandleChallengeAsync(RpcEnvelope env)
    {
        long pid = RpcCodec.PidOf(env.OpId);
        string trace = RpcCodec.TraceOf(env.OpId);
        var req = RpcCodec.Deserialize<ReqArenaChallenge>(env.Payload);

        if (req.TargetPid == pid || req.TargetPid <= 0)
            return Ok(new ResArenaResult { Code = ErrorCode.InvalidParam, Message = "目标非法" });

        // ① 次数（DB 原子扣减，防并发刷次数）
        if (!_db.TryConsumeChallenge(pid, MaxChallengesPerDay))
            return Ok(new ResArenaResult { Code = ErrorCode.InvalidParam, Message = "今日挑战次数已用完" });

        // ② 双方战力
        var me = await QueryStatsAsync(pid).ConfigureAwait(false);
        var op = await QueryStatsAsync(req.TargetPid).ConfigureAwait(false);

        if (me == null) return Ok(new ResArenaResult { Code = ErrorCode.PlayerNotFound, Message = "我的战力数据缺失" });
        if (op == null) return Ok(new ResArenaResult { Code = ErrorCode.NotFound, Message = "对手不存在" });

        long myPower = Power(me.Value.attack, me.Value.defense, me.Value.maxHp, me.Value.level);
        long opPower = Power(op.Value.attack, op.Value.defense, op.Value.maxHp, op.Value.level);

        // ③ 结算：战力差 + ±15% 随机（弱队有翻盘机会，但强队胜率明显更高）
        double roll = 0.85 + Random.Shared.NextDouble() * 0.30;
        bool win = myPower * roll >= opPower;

        int delta = win ? WinDelta : LoseDelta;

        // ③ 原子相对更新（并发/多实例下不丢更新），并读回新分
        var (ok, newScore, _, _) = _db.ApplyResult(pid, delta, win);
        if (!ok) Interlocked.Increment(ref _dbFail);
        _db.AddRecord(pid, req.TargetPid, win, delta,
            $"{(win ? "胜" : "负")} vs {op.Value.name}(战力 {opPower}) 我的战力 {myPower}");

        Interlocked.Increment(ref _challenges);
        if (win) Interlocked.Increment(ref _wins);

        PublishRank(pid, newScore);

        long coin = 0;
        string message = "";

        if (win)
        {
            coin = WinCoin;

            // 胜场奖励：失败重试一次；仍失败就记 Error + 计数（可凭 trace 人工补发）
            if (!await GrantWinCoinAsync(pid, coin, trace).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _rewardFail);
                message = "奖励发放失败，可联系客服补发";
            }
        }

        int used = _db.UsedToday(pid);

        return Ok(new ResArenaResult
        {
            Code = ErrorCode.Ok,
            Win = win,
            Score = newScore,
            ScoreDelta = delta,
            MyRank = MyRank(pid),
            RewardCoin = coin,
            ChallengesLeft = Math.Max(0, MaxChallengesPerDay - used),
            Log = $"我的战力 {myPower} vs {op.Value.name} 战力 {opPower} → {(win ? "胜利" : "失败")}",
            Message = message,
        });
    }

    // =================================================================
    //  工具
    // =================================================================

    /// <summary>战力公式（P2 简化版）：攻防算双倍，血算一半，等级给固定底分。</summary>
    private static long Power(int attack, int defense, int maxHp, int level)
        => attack * 2L + defense * 2L + maxHp / 2L + level * 10L;

    private static void PublishRank(long pid, int score)
    {
        if (!RedisBus.IsAvailable) return;

        try
        {
            RedisBus.Db.SortedSetAdd(RedisBus.Key("rank:arena"), pid, score);
        }
        catch (Exception ex) { Log.Debug($"[battle] 榜写入失败 pid={pid}: {ex.Message}"); }
    }

    private static int MyRank(long pid)
    {
        if (!RedisBus.IsAvailable) return 0;

        try
        {
            long? rank = RedisBus.Db.SortedSetRank(RedisBus.Key("rank:arena"), pid, Order.Descending);
            return rank == null ? 0 : (int)rank.Value + 1;
        }
        catch { return 0; }
    }

    /// <summary>向 Base 要一份战力快照（Base 是属性唯一来源）。</summary>
    private static async Task<(string name, int level, int attack, int defense, int maxHp)?> QueryStatsAsync(long pid)
    {
        try
        {
            var env = await RpcClient.For("base")
                .CallAsync(RpcMethod.PlayerStats, new RpcPlayerStatsReq { PlayerId = pid },
                           opId: RpcCodec.MakeOpId(pid, 0, ""))
                .ConfigureAwait(false);

            if (env?.Payload == null) return null;

            var st = RpcCodec.Deserialize<RpcPlayerStatsResp>(env.Payload);
            if (st.Code != ErrorCode.Ok) return null;

            return (st.Name ?? "", st.Level, st.Attack, st.Defense, st.MaxHp);
        }
        catch (Exception ex)
        {
            Log.Warn($"[battle] 查战力失败 pid={pid}: {ex.Message}");
            return null;
        }
    }

    /// <summary>发胜场金币：失败重试一次；仍失败返回 false（调用方计数 + 记 Error）。</summary>
    private static async Task<bool> GrantWinCoinAsync(long pid, long coin, string trace)
    {
        if (coin <= 0) return true;

        string opId = RpcCodec.MakeOpId(pid, 0, trace ?? "");

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var env = await RpcClient.For("base")
                    .CallAsync(RpcMethod.AddCoin, new RpcAddCoinReq { Delta = coin, Reason = "arena_win" }, opId: opId)
                    .ConfigureAwait(false);

                int code = env?.Payload != null ? RpcCodec.Deserialize<RpcAck>(env.Payload).Code : ErrorCode.SystemErr;
                if (code == ErrorCode.Ok) return true;

                Log.Warn($"[battle] 发奖返回 code={code}（第 {attempt + 1} 次）pid={pid}");
            }
            catch (Exception ex)
            {
                Log.Warn($"[battle] 发奖异常（第 {attempt + 1} 次）pid={pid}: {ex.Message}");
            }
        }

        Log.Error($"[battle] 胜场奖励发放失败 pid={pid} coin={coin} trace={trace} —— 需人工补发");
        return false;
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}
