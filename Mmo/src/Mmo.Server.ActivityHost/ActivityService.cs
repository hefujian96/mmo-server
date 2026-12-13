using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Server.Data;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.ActivityHost;

/// <summary>
/// Activity 服务：**活动 / 每日 / 赛季**。
///
/// <para>
/// 从 Base 里拆出来的第一个"非数据类"服务。拆它的理由（服务划分判据）：
/// ① 它是**定时批处理 + 每日重置**的节奏，和"玩家在线请求"完全不同；
/// ② 它要跨服务编排（发奖走 Base、通知走 Chat 推送总线）；
/// ③ 它的数据（活动进度/签到）和角色数据是两张表。
/// </para>
///
/// <para>
/// 状态：纯 DB（`player_daily`）+ 配置文件（`Configs/activities.json`），**无内存状态机**，
/// 所以可以随便重启。
/// </para>
/// </summary>
public sealed class ActivityService : IDisposable
{
    private readonly Mmo.Server.Core.Base.IPlayerStore _store;
    private readonly RpcServer _rpc;
    private readonly RewardOrders _orders;
    private readonly ActivityConfig _cfg;

    private long _signIns;
    private long _dailyLogins;
    private long _rewardFail;

    public ActivityService(string connectionString, int port, ActivityConfig cfg)
    {
        _cfg = cfg ?? ActivityConfig.Empty();
        _orders = new RewardOrders(connectionString);
        _store = Mmo.Server.Core.Base.StoreFactory.Create(connectionString);
        _rpc = new RpcServer("activity", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose()
    {
        _rpc.Dispose();
        try { _store?.Dispose(); } catch { }
    }

    public string Stats =>
        $"signIns={Interlocked.Read(ref _signIns)} dailyLogins={Interlocked.Read(ref _dailyLogins)} " +
        $"rewardFail={Interlocked.Read(ref _rewardFail)} " +
        $"activities={_cfg.Activities.Count} resetHour={_cfg.DailyResetHour}";

    // =================================================================
    //  RPC
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.SignIn, async env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            string trace = RpcCodec.TraceOf(env.OpId);

            var today = DateTime.Now;
            string dayKey = "sign:" + today.ToString("yyyy-MM-dd");
            const long coin = 200;
            const int tid = 5009, num = 1;
            var order = await _orders.ReserveAsync(pid, dayKey,
                new RpcGrantRewardReq { Coin = coin, Tid = tid, Num = num, Reason = "sign_in" });
            var result = order == null ? ErrorCode.Ok : await order.DeliverAsync(trace);
            if (result != ErrorCode.Ok)
            {
                Interlocked.Increment(ref _rewardFail);
                return Ok(new ResSignIn { Code = result ?? ErrorCode.Timeout,
                    Message = result == null ? "奖励待确认" : "奖励未发放，请重试" });
            }
            int days = _store.CountDaily(pid, "sign:" + today.ToString("yyyy-MM"));
            if (order == null)
                return Ok(new ResSignIn { Code = ErrorCode.Ok, SignedDays = days, Message = "今天已经签过了" });

            Interlocked.Increment(ref _signIns);

            return Ok(new ResSignIn
            {
                Code = ErrorCode.Ok,
                SignedDays = days,
                RewardCoin = coin,
                RewardTid = tid,
                RewardNum = num,
            });
        });

        _rpc.Register(RpcMethod.DailyLogin, async env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            string trace = RpcCodec.TraceOf(env.OpId);

            string dayKey = "login:" + DateTime.Now.ToString("yyyy-MM-dd");

            const long coin = 100;
            var order = await _orders.ReserveAsync(pid, dayKey, new RpcGrantRewardReq { Coin = coin, Reason = "daily_login" });
            if (order == null) return Ok(new ResDailyLogin { Code = ErrorCode.Ok, Granted = false, Message = "今天已领过" });
            var result = await order.DeliverAsync(trace);
            if (result != ErrorCode.Ok)
            {
                Interlocked.Increment(ref _rewardFail);
                return Ok(new ResDailyLogin { Code = result ?? ErrorCode.Timeout,
                    Message = result == null ? "奖励待确认" : "奖励未发放，请重试" });
            }

            Interlocked.Increment(ref _dailyLogins);

            return Ok(new ResDailyLogin { Code = ErrorCode.Ok, Granted = true, RewardCoin = coin });
        });

        _rpc.Register(RpcMethod.ActivityList, _ => Ok(_cfg.ToRes()));
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}

// =====================================================================
//  活动配置
// =====================================================================

public sealed class ActivityConfig
{
    /// <summary>每日重置小时（本地时间），只用于展示/说明；签到按自然日切。</summary>
    public int DailyResetHour { get; set; } = 5;

    public List<ActivityEntry> Activities { get; set; } = new();

    public sealed class ActivityEntry
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string Desc { get; set; } = "";

        /// <summary>Unix 秒；0 = 不限（常开）。</summary>
        public long StartAt { get; set; }
        public long EndAt { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ActivityConfig Load(string baseDir)
    {
        foreach (var path in Candidates(baseDir))
        {
            try
            {
                if (!File.Exists(path)) continue;
                var cfg = JsonSerializer.Deserialize<ActivityConfig>(File.ReadAllText(path), JsonOpts);
                if (cfg == null) continue;
                Log.Info($"[activity] 载入配置 {path}（{cfg.Activities.Count} 个活动）");
                return cfg;
            }
            catch (Exception ex)
            {
                Log.Warn($"[activity] 读取配置 {path} 失败（用默认值）：{ex.Message}");
            }
        }

        return Empty();
    }

    public static ActivityConfig Empty() => new();

    private static IEnumerable<string> Candidates(string baseDir)
    {
        yield return Path.Combine(baseDir, "Configs", "activities.json");
        yield return Path.Combine(baseDir, "activities.json");
        yield return Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Configs", "activities.json"));
    }

    public ResActivityList ToRes()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var list = new ActivityInfo[Activities.Count];
        for (int i = 0; i < Activities.Count; i++)
        {
            var a = Activities[i];
            int state = 1;
            if (a.StartAt > 0 && now < a.StartAt) state = 0;
            else if (a.EndAt > 0 && now > a.EndAt) state = 2;

            list[i] = new ActivityInfo
            {
                Id = a.Id,
                Name = a.Name ?? "",
                Desc = a.Desc ?? "",
                State = state,
                StartAt = a.StartAt,
                EndAt = a.EndAt,
            };
        }

        return new ResActivityList { Code = ErrorCode.Ok, Activities = list };
    }
}
