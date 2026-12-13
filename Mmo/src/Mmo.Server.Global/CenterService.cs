using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Redis;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

/// <summary>
/// Center 服务：**公会 / 好友 / 排行**。
///
/// <para>
/// 线程模型：**单线程 actor（内存状态）+ handler 线程同步落库**。
/// </para>
/// <list type="bullet">
/// <item>actor 内只改内存（公会树/好友/申请），所以不需要锁，顺序天然确定；</item>
/// <item>DB 写在 actor **之外**、由当前 handler 线程同步执行，**回包前一定落库**；</item>
/// <item>补名字（Base 批量资料）也是 actor 之外的一次 RPC，避免 N 次查库。</item>
/// </list>
///
/// <para>包 1（数据正确性）：好友落库 + 启动加载、公会增量写库、memberCnt + 人数上限。</para>
/// <para>包 2（功能补齐）：入会申请/审批、踢人、职位/转让、公会公告、好友申请/同意、真实名字 + 在线状态。</para>
/// </summary>
public sealed class CenterService : IDisposable
{
    /// <summary>公会人数上限（可用 MMO_GUILD_MAX 覆盖）。</summary>
    private static readonly int MaxGuildMembers = EnvInt("MMO_GUILD_MAX", 200);

    /// <summary>单个公会最多挂多少条入会申请。</summary>
    private const int MaxGuildApplies = 100;

    /// <summary>每人最多挂多少条好友申请。</summary>
    private const int MaxFriendApplies = 100;

    /// <summary>名字/等级缓存有效期。</summary>
    private const int NameTtlMs = 600_000;

    private sealed class NameEntry
    {
        public string Name = "";
        public int Level;
        public long AtMs;
    }

    private readonly Dictionary<long, Guild> _guilds = new();
    private readonly Dictionary<long, long> _playerGuild = new();                  // pid → gid
    private readonly Dictionary<string, long> _guildByName = new(StringComparer.Ordinal);

    private readonly Dictionary<long, HashSet<long>> _friends = new();            // pid → set
    private readonly Dictionary<long, Dictionary<long, GuildApply>> _guildApplies = new();   // gid → pid → apply
    private readonly Dictionary<long, Dictionary<long, FriendApply>> _friendApplies = new(); // targetPid → fromPid → apply

    private readonly HashSet<long> _online = new();

    /// <summary>P1：好友备注（pid → friendPid → 备注）。</summary>
    private readonly Dictionary<long, Dictionary<long, string>> _remarks = new();

    /// <summary>P1：社交黑名单（pid → 被自己屏蔽的人）。</summary>
    private readonly Dictionary<long, HashSet<long>> _blocks = new();

    /// <summary>pid → 名字/等级缓存（好友列表、公会成员、申请列表共用）。</summary>
    private readonly Dictionary<long, NameEntry> _names = new();

    // ---- 队伍（P0，纯内存：队伍是临时关系，重启即散）----
    private sealed class Team
    {
        public long Id;
        public long LeaderPid;
        public readonly List<long> Members = new();
    }

    private const int MaxTeamMembers = 5;

    private readonly Dictionary<long, Team> _teams = new();
    private readonly Dictionary<long, long> _playerTeam = new();   // pid → teamId
    private long _nextTeamId = 1;
    private long _teamOps;

    private long _nextGuildId = 1;

    /// <summary>
    /// 公会数据版本：任何成员变化都 +1。
    /// Chat 靠它判断"要不要重推全量"，同时也用于识别分片属于哪一轮同步。
    /// </summary>
    private long _guildVersion = 1;

    /// <summary>最近一次成功推给 Chat 的版本。</summary>
    private long _lastPushedVersion;

    /// <summary>正在推全量（防止定时器和触发同时推）。</summary>
    private int _guildSyncPushing;

    private const int GuildSyncChunkSize = 2000;

    private Timer _guildSyncTimer;

    /// <summary>内存状态线程（禁止 I/O）。</summary>
    private readonly SingleThreadActor _state = new("center-state");

    private readonly GlobalDb _db;
    private readonly RpcServer _rpc;

    // 统计（日志用）
    private long _guildOps;
    private long _friendOps;
    private long _applyOps;
    private long _dbFail;

    public CenterService(string connectionString, int port)
    {
        _db = new GlobalDb(connectionString);
        _rpc = new RpcServer("center", port);

        Register();

        // ---- 启动加载：公会 / 好友 / 申请（包 1 的核心：重启不再丢好友）----
        _db.LoadGuilds(_guilds, _playerGuild, out long next);
        _nextGuildId = next;
        _db.LoadFriends(_friends);
        _db.LoadFriendRemarks(_remarks);
        _db.LoadSocialBlocks(_blocks);

        foreach (var g in _guilds.Values) _guildByName[g.Name] = g.Id;

        foreach (var a in _db.LoadGuildApplies()) GetGuildApplyBucket(a.GuildId)[a.PlayerId] = a;
        foreach (var a in _db.LoadFriendApplies()) GetFriendApplyBucket(a.TargetPid)[a.PlayerId] = a;

        Log.Info($"[center] 启动加载完成：公会 {_guilds.Count}、好友关系 {_friends.Count} 人、" +
                 $"入会申请 {_guildApplies.Count} 个公会、好友申请 {_friendApplies.Count} 人");
    }

    public void Start()
    {
        _rpc.Start();

        // 公会成员全量同步给 Chat：变化后立刻推一次（版本号变化才推），
        // 另加一个 10s 的兜底定时器（漏推/重连自愈）。
        _guildSyncTimer = new Timer(_ =>
        {
            if (Volatile.Read(ref _guildVersion) == Interlocked.Read(ref _lastPushedVersion)) return;
            _ = PushGuildSyncAsync();
        }, null, 10_000, 10_000);
    }

    public void Dispose()
    {
        try { _guildSyncTimer?.Dispose(); } catch { }
        _rpc.Dispose();
        _state.Dispose();
    }

    public string Stats =>
        $"stateQ={_state.Depth} guilds={_guilds.Count} members={_playerGuild.Count} " +
        $"friends={_friends.Count} applies={_guildApplies.Count}/{_friendApplies.Count} " +
        $"online={_online.Count} ver={Volatile.Read(ref _guildVersion)} " +
        $"guildOps={Interlocked.Read(ref _guildOps)} friendOps={Interlocked.Read(ref _friendOps)} " +
        $"applyOps={Interlocked.Read(ref _applyOps)} dbFail={Interlocked.Read(ref _dbFail)}";

    private static int EnvInt(string name, int fallback)
        => int.TryParse(Environment.GetEnvironmentVariable(name), out int v) && v > 0 ? v : fallback;

    // =================================================================
    //  注册
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.GuildCreate, env => GlobalRpc.HandleAsync<ReqGuildCreate>(env, GuildCreateAsync));
        _rpc.Register(RpcMethod.GuildApply, env => GlobalRpc.HandleAsync<ReqGuildJoin>(env, GuildApplyAsync));
        _rpc.Register(RpcMethod.GuildLeave, env => GlobalRpc.HandleAsync<ReqGuildLeave>(env, GuildLeaveAsync));
        _rpc.Register(RpcMethod.GuildInfo, env => GlobalRpc.HandleAsync<ReqGuildInfo>(env, GuildInfoAsync));
        _rpc.Register(RpcMethod.GuildApprove, env => GlobalRpc.HandleAsync<ReqGuildApprove>(env, GuildApproveAsync));
        _rpc.Register(RpcMethod.GuildApplyList, env => GlobalRpc.HandleAsync<ReqGuildApplyList>(env, GuildApplyListAsync));
        _rpc.Register(RpcMethod.GuildKick, env => GlobalRpc.HandleAsync<ReqGuildKick>(env, GuildKickAsync));
        _rpc.Register(RpcMethod.GuildSetPosition, env => GlobalRpc.HandleAsync<ReqGuildSetPosition>(env, GuildSetPositionAsync));
        _rpc.Register(RpcMethod.GuildSetNotice, env => GlobalRpc.HandleAsync<ReqGuildSetNotice>(env, GuildSetNoticeAsync));

        // 资料页：查某个玩家所在公会
        _rpc.Register(RpcMethod.GuildOfPlayer, async env =>
        {
            var req = RpcCodec.Deserialize<RpcGuildOfPlayerReq>(env.Payload);
            var resp = await _state.RunAsync(() => BuildGuildOfPlayer(req.TargetPid)).ConfigureAwait(false);
            return new RpcEnvelope { Code = 0, Payload = RpcCodec.Serialize(resp) };
        });

        // Chat 请求重推公会成员全量（Chat 启动时触发一次）
        _rpc.Register(RpcMethod.GuildSyncAll, HandleGuildSyncAll);

        _rpc.Register(RpcMethod.FriendAdd, env => GlobalRpc.HandleAsync<ReqFriendAdd>(env, FriendApplyAsync));
        _rpc.Register(RpcMethod.FriendApprove, env => GlobalRpc.HandleAsync<ReqFriendApprove>(env, FriendApproveAsync));
        _rpc.Register(RpcMethod.FriendApplyList, env => GlobalRpc.HandleAsync<ReqFriendApplyList>(env, FriendApplyListAsync));
        _rpc.Register(RpcMethod.FriendRemove, env => GlobalRpc.HandleAsync<ReqFriendRemove>(env, FriendRemoveAsync));
        _rpc.Register(RpcMethod.FriendList, env => GlobalRpc.HandleAsync<ReqFriendList>(env, FriendListAsync));
        _rpc.Register(RpcMethod.FriendRemark, env => GlobalRpc.HandleAsync<ReqFriendRemark>(env, FriendRemarkAsync));
        _rpc.Register(RpcMethod.FriendBlock, env => GlobalRpc.HandleAsync<ReqFriendBlock>(env, FriendBlockAsync));
        _rpc.Register(RpcMethod.FriendBlockList, env => GlobalRpc.HandleAsync<ReqFriendBlockList>(env, FriendBlockListAsync));

        // 网关 → Center：上下线通知（单向）
        _rpc.Register(RpcMethod.FriendOnline, HandleOnline);

        if (Mmo.Shared.Redis.RankWriter.Enabled)
        {
            _rpc.Register(RpcMethod.RankTop, env => GlobalRpc.HandleAsync<ReqRankTop>(env, RankTopAsync));
            _rpc.Register(RpcMethod.RankMyRank, env => GlobalRpc.HandleAsync<ReqRankMyRank>(env, RankMyRankAsync));
        }

        // ---- 队伍 ----
        _rpc.Register(RpcMethod.TeamCreate, env => GlobalRpc.HandleAsync<ReqTeamCreate>(env, TeamCreateAsync));
        _rpc.Register(RpcMethod.TeamInvite, env => GlobalRpc.HandleAsync<ReqTeamInvite>(env, TeamInviteAsync));
        _rpc.Register(RpcMethod.TeamLeave, env => GlobalRpc.HandleAsync<ReqTeamLeave>(env, TeamLeaveAsync));
        _rpc.Register(RpcMethod.TeamKick, env => GlobalRpc.HandleAsync<ReqTeamKick>(env, TeamKickAsync));
        _rpc.Register(RpcMethod.TeamInfo, env => GlobalRpc.HandleAsync<ReqTeamInfo>(env, TeamInfoAsync));
        _rpc.Register(RpcMethod.TeamSetLeader, env => GlobalRpc.HandleAsync<ReqTeamSetLeader>(env, TeamSetLeaderAsync));
    }

    /// <summary>Chat 请求重推公会成员全量：立刻返回，推送在后台做（不阻塞 Chat 的启动流程）。</summary>
    private RpcEnvelope HandleGuildSyncAll(RpcEnvelope env)
    {
        _ = PushGuildSyncAsync();
        return new RpcEnvelope { Code = 0 };
    }

    private RpcEnvelope HandleOnline(RpcEnvelope env)
    {
        var req = RpcCodec.Deserialize<RpcFriendOnline>(env.Payload);
        if (req != null && req.PlayerId > 0) _state.Post(() => ApplyOnline(req));
        return new RpcEnvelope { Code = 0 };
    }

    private void ApplyOnline(RpcFriendOnline req)
    {
        if (req.Online)
        {
            _online.Add(req.PlayerId);
            SetName(req.PlayerId, req.Name, req.Level);
        }
        else
        {
            _online.Remove(req.PlayerId);
        }
    }

    /// <summary>
    /// actor 内改内存 → 回到 handler 线程同步落库 → 回包。
    /// 落库不在 actor 里，所以其他玩家的事件不会被 DB 抖动卡住；但本请求会等 DB，保证持久化。
    /// </summary>
    private async Task<IMessage> RunStateAsync(Func<(IMessage resp, List<Action> io)> fn)
    {
        var (resp, io) = await _state.RunAsync(fn).ConfigureAwait(false);

        for (int i = 0; i < io.Count; i++)
        {
            try { io[i](); }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _dbFail);
                Log.Error("[center] 落库失败", ex);
            }
        }

        return resp;
    }

    /// <summary>
    /// 公会成员变更后**立刻**把全量重推给 Chat。
    /// <para>PushGuildSyncAsync 自带"同一时刻只推一份"的保护，这里可以放心 fire-and-forget。</para>
    /// </summary>
    private void ScheduleGuildSync() => _ = PushGuildSyncAsync();

    // =================================================================
    //  名字缓存 / 批量补名字（actor 外调用 Base）
    // =================================================================

    private void SetName(long pid, string name, int level)
    {
        if (pid <= 0) return;

        if (!_names.TryGetValue(pid, out var e))
        {
            e = new NameEntry();
            _names[pid] = e;
        }

        if (!string.IsNullOrEmpty(name)) e.Name = name;
        if (level > 0) e.Level = level;
        e.AtMs = Environment.TickCount64;
    }

    private bool TryGetName(long pid, out string name, out int level)
    {
        if (_names.TryGetValue(pid, out var e) && Environment.TickCount64 - e.AtMs <= NameTtlMs)
        {
            name = e.Name;
            level = e.Level;
            return !string.IsNullOrEmpty(name);
        }

        name = null;
        level = 0;
        return false;
    }

    /// <summary>
    /// P1：给某个在线玩家发一条通用通知 —— 走 **Chat 的按 pid 推送总线**。
    /// <para>Best-effort：玩家不在线/推送失败只记 debug，不影响主流程。</para>
    /// </summary>
    private static void NotifyPlayer(long pid, int kind, string text, long arg1 = 0)
    {
        if (pid <= 0) return;

        try
        {
            var body = RpcCodec.Serialize(new ResNotify { Kind = kind, Text = text ?? "", Arg1 = arg1 });

            _ = RpcClient.For("chat").PostAsync(RpcMethod.ChatPush, new RpcChatPush
            {
                PlayerId = pid,
                MsgId = Msg.ResNotify,
                Body = body,
            });
        }
        catch (Exception ex)
        {
            Log.Debug($"[center] 通知失败 pid={pid}: {ex.Message}");
        }
    }

    /// <summary>
    /// actor 外：把缺失的名字一次性向 Base 批量补齐（1 次 RPC），并写回缓存。
    /// </summary>
    private async Task<Dictionary<long, (string name, int level)>> FetchProfilesAsync(List<long> pids)
    {
        var result = new Dictionary<long, (string, int)>();
        if (pids == null || pids.Count == 0) return result;

        try
        {
            var resp = await RpcClient.For("base")
                .CallAsync(RpcMethod.PlayerProfiles, new RpcProfilesReq { Pids = pids.ToArray() }, 3000)
                .ConfigureAwait(false);

            if (resp.Code != 0)
            {
                Log.Warn($"[center] 批量取资料失败 code={resp.Code} {resp.Error}");
                return result;
            }

            var profiles = RpcCodec.Deserialize<RpcProfilesResp>(resp.Payload);
            var items = profiles?.Items;
            if (items == null) return result;

            var updates = new List<(long pid, string name, int level)>(items.Length);
            for (int i = 0; i < items.Length; i++)
            {
                var p = items[i];
                if (p == null || p.PlayerId <= 0) continue;
                result[p.PlayerId] = (p.Name ?? "", p.Level);
                updates.Add((p.PlayerId, p.Name ?? "", p.Level));
            }

            if (updates.Count > 0) _state.Post(() =>
            {
                for (int i = 0; i < updates.Count; i++) SetName(updates[i].pid, updates[i].name, updates[i].level);
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"[center] 批量取资料异常：{ex.Message}");
        }

        return result;
    }

    // =================================================================
    //  公会：查询与权限
    // =================================================================

    private Guild GuildOf(long pid) => _playerGuild.TryGetValue(pid, out long gid)
        && _guilds.TryGetValue(gid, out var g) ? g : null;

    private static GuildMember FindMember(Guild g, long pid)
    {
        for (int i = 0; i < g.Members.Count; i++)
            if (g.Members[i].PlayerId == pid) return g.Members[i];
        return null;
    }

    private static byte PositionOf(Guild g, long pid) => FindMember(g, pid)?.Position ?? 255;

    /// <summary>会长 = 2，副会长 = 1。</summary>
    private static bool CanManage(Guild g, long pid)
    {
        byte pos = PositionOf(g, pid);
        return pos == 2 || pos == 1;
    }

    private static bool IsLeader(Guild g, long pid) => g.LeaderPid == pid || PositionOf(g, pid) == 2;

    private Dictionary<long, GuildApply> GetGuildApplyBucket(long gid)
    {
        if (!_guildApplies.TryGetValue(gid, out var d))
        {
            d = new Dictionary<long, GuildApply>();
            _guildApplies[gid] = d;
        }
        return d;
    }

    private Dictionary<long, FriendApply> GetFriendApplyBucket(long targetPid)
    {
        if (!_friendApplies.TryGetValue(targetPid, out var d))
        {
            d = new Dictionary<long, FriendApply>();
            _friendApplies[targetPid] = d;
        }
        return d;
    }

    private static ResGuild GuildView(Guild g) => new()
    {
        Code = 0,
        GuildId = g.Id,
        Name = g.Name,
        Level = g.Level,
        LeaderPid = g.LeaderPid,
        Notice = g.Notice ?? "",
        Exp = g.Exp,
        MemberCount = g.Members.Count,
    };

    // =================================================================
    //  公会：基础操作
    // =================================================================

    private async Task<IMessage> GuildCreateAsync(long pid, ReqGuildCreate req)
    {
        var resp = await RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (string.IsNullOrWhiteSpace(req.Name))
                return (GuildViewFail(ErrorCode.InvalidParam, "名字为空"), io);

            if (_playerGuild.ContainsKey(pid))
                return (GuildViewFail(ErrorCode.AlreadyInGuild, "已在公会"), io);

            if (_guildByName.ContainsKey(req.Name))
                return (GuildViewFail(ErrorCode.InvalidParam, "重名"), io);

            var g = new Guild
            {
                Id = _nextGuildId++,
                Name = req.Name,
                LeaderPid = pid,
            };

            // 建会者名字：优先用缓存（网关上下线通知里带过），否则留空由响应补
            TryGetName(pid, out string myName, out _);
            g.Members.Add(new GuildMember
            {
                PlayerId = pid,
                Name = myName ?? "",
                Position = 2,
                JoinAt = NowSec(),
            });

            _guilds[g.Id] = g;
            _guildByName[g.Name] = g.Id;
            _playerGuild[pid] = g.Id;
            _guildVersion++;
            Interlocked.Increment(ref _guildOps);

            var snapshot = g.Clone();
            io.Add(() => _db.SaveGuildMeta(snapshot));
            var leader = g.Members[0];
            io.Add(() => _db.AddGuildMember(g.Id, leader));

            return (GuildView(g), io);
        }).ConfigureAwait(false);

        if (((ResGuild)resp).Code == 0) ScheduleGuildSync();
        return resp;
    }

    /// <summary>申请入会（不再是"直接加入"）。</summary>
    private Task<IMessage> GuildApplyAsync(long pid, ReqGuildJoin req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (req.GuildId <= 0) return (GuildViewFail(ErrorCode.InvalidParam, "公会 id 非法"), io);

            if (_playerGuild.ContainsKey(pid))
                return (GuildViewFail(ErrorCode.AlreadyInGuild, "已在公会"), io);

            if (!_guilds.TryGetValue(req.GuildId, out var g))
                return (GuildViewFail(ErrorCode.GuildNotFound, "公会不存在"), io);

            if (g.Members.Count >= MaxGuildMembers)
                return (GuildViewFail(ErrorCode.GuildFull, $"公会已满（{MaxGuildMembers} 人）"), io);

            var bucket = GetGuildApplyBucket(g.Id);
            if (bucket.ContainsKey(pid))
                return (new ResGuild { Code = 0, GuildId = g.Id, Name = g.Name, Message = "已申请，等待审批" }, io);

            if (bucket.Count >= MaxGuildApplies)
                return (GuildViewFail(ErrorCode.SystemErr, "申请过多，请稍后"), io);

            TryGetName(pid, out string name, out int level);

            var apply = new GuildApply
            {
                GuildId = g.Id,
                PlayerId = pid,
                Name = name ?? (req.Name ?? ""),
                Level = level,
                CreatedAt = NowSec(),
            };

            bucket[pid] = apply;
            Interlocked.Increment(ref _applyOps);

            var snapshot = apply;
            io.Add(() => _db.SaveGuildApply(snapshot));

            return (new ResGuild { Code = 0, GuildId = g.Id, Name = g.Name, Message = "已提交申请" }, io);
        });

    private async Task<IMessage> GuildApproveAsync(long pid, ReqGuildApprove req)
    {
        var resp = await RunStateAsync(() =>
        {
            var io = new List<Action>();

            var g = GuildOf(pid);
            if (g == null) return (GuildViewFail(ErrorCode.GuildNotFound, "无公会"), io);
            if (!CanManage(g, pid)) return (GuildViewFail(ErrorCode.NoPermission, "需要会长/副会长"), io);

            var bucket = GetGuildApplyBucket(g.Id);
            if (!bucket.TryGetValue(req.PlayerId, out var apply))
                return (GuildViewFail(ErrorCode.NotFound, "申请不存在"), io);

            bucket.Remove(req.PlayerId);
            Interlocked.Increment(ref _applyOps);
            io.Add(() => _db.DeleteGuildApply(g.Id, req.PlayerId));

            if (!req.Accept)
                return (new ResGuild { Code = 0, GuildId = g.Id, Name = g.Name, Message = "已拒绝" }, io);

            if (_playerGuild.ContainsKey(req.PlayerId))
                return (GuildViewFail(ErrorCode.AlreadyInGuild, "对方已在其它公会"), io);

            if (g.Members.Count >= MaxGuildMembers)
                return (GuildViewFail(ErrorCode.GuildFull, $"公会已满（{MaxGuildMembers} 人）"), io);

            var member = new GuildMember
            {
                PlayerId = req.PlayerId,
                Name = apply.Name ?? "",
                Position = 0,
                JoinAt = NowSec(),
            };

            g.Members.Add(member);
            _playerGuild[req.PlayerId] = g.Id;
            _guildVersion++;
            Interlocked.Increment(ref _guildOps);

            var meta = g.Clone();
            io.Add(() => _db.SaveGuildMeta(meta));
            io.Add(() => _db.AddGuildMember(g.Id, member));

            // P1：通知申请人（走 Chat 推送总线）
            long applicant = req.PlayerId;
            long guildId = g.Id;
            string guildName = g.Name ?? "";
            io.Add(() => NotifyPlayer(applicant, NotifyKind.GuildApproved,
                $"{guildName} 通过了你的入会申请", guildId));

            return (GuildView(g), io);
        }).ConfigureAwait(false);

        if (((ResGuild)resp).Code == 0) ScheduleGuildSync();
        return resp;
    }

    private Task<IMessage> GuildApplyListAsync(long pid, ReqGuildApplyList _)
        => _state.RunAsync<IMessage>(() =>
        {
            var g = GuildOf(pid);
            if (g == null) return new ResGuildApplies { Code = ErrorCode.GuildNotFound };

            if (!_guildApplies.TryGetValue(g.Id, out var bucket) || bucket.Count == 0)
                return new ResGuildApplies { Code = 0, Applies = Array.Empty<GuildApplyInfo>() };

            var list = new GuildApplyInfo[bucket.Count];
            int i = 0;

            foreach (var a in bucket.Values)
            {
                list[i++] = new GuildApplyInfo
                {
                    PlayerId = a.PlayerId,
                    Name = a.Name ?? "",
                    Level = a.Level,
                    CreatedAt = a.CreatedAt,
                };
            }

            return new ResGuildApplies { Code = 0, Applies = list };
        });

    private async Task<IMessage> GuildKickAsync(long pid, ReqGuildKick req)
    {
        var resp = await RunStateAsync(() =>
        {
            var io = new List<Action>();

            var g = GuildOf(pid);
            if (g == null) return (GuildViewFail(ErrorCode.GuildNotFound, "无公会"), io);
            if (!CanManage(g, pid)) return (GuildViewFail(ErrorCode.NoPermission, "需要会长/副会长"), io);

            if (req.TargetPid == pid)
                return (GuildViewFail(ErrorCode.InvalidParam, "不能踢自己（可用退出公会）"), io);

            if (req.TargetPid == g.LeaderPid || PositionOf(g, req.TargetPid) == 2)
                return (GuildViewFail(ErrorCode.NoPermission, "不能踢会长"), io);

            var m = FindMember(g, req.TargetPid);
            if (m == null) return (GuildViewFail(ErrorCode.NotFound, "对方不在公会"), io);

            g.Members.Remove(m);
            _playerGuild.Remove(req.TargetPid);
            _guildVersion++;
            Interlocked.Increment(ref _guildOps);

            var meta = g.Clone();
            long gid = g.Id, target = req.TargetPid;
            io.Add(() => _db.SaveGuildMeta(meta));
            io.Add(() => _db.RemoveGuildMember(gid, target));

            // P1：通知被踢的人
            string guildName = g.Name ?? "";
            io.Add(() => NotifyPlayer(target, NotifyKind.GuildKicked, $"你被移出公会 {guildName}", gid));

            return (GuildView(g), io);
        }).ConfigureAwait(false);

        if (((ResGuild)resp).Code == 0) ScheduleGuildSync();
        return resp;
    }

    private async Task<IMessage> GuildSetPositionAsync(long pid, ReqGuildSetPosition req)
    {
        var resp = await RunStateAsync(() =>
        {
            var io = new List<Action>();

            var g = GuildOf(pid);
            if (g == null) return (GuildViewFail(ErrorCode.GuildNotFound, "无公会"), io);
            if (!IsLeader(g, pid)) return (GuildViewFail(ErrorCode.NoPermission, "只有会长能改职位"), io);

            if (req.Position > 2) return (GuildViewFail(ErrorCode.InvalidParam, "职位非法"), io);
            if (req.TargetPid == pid) return (GuildViewFail(ErrorCode.InvalidParam, "不能改自己"), io);

            var m = FindMember(g, req.TargetPid);
            if (m == null) return (GuildViewFail(ErrorCode.NotFound, "对方不在公会"), io);

            m.Position = req.Position;

            var writes = new List<(long pid, byte pos)>(2);
            writes.Add((m.PlayerId, m.Position));

            if (req.Position == 2)
            {
                // 转让会长：原会长降为副会长（避免出现"没有会长"的空档）
                g.LeaderPid = m.PlayerId;

                var oldLeader = FindMember(g, pid);
                if (oldLeader != null && oldLeader.PlayerId != m.PlayerId)
                {
                    oldLeader.Position = 1;
                    writes.Add((oldLeader.PlayerId, 1));
                }
            }

            _guildVersion++;
            Interlocked.Increment(ref _guildOps);

            long gid = g.Id;
            var meta = g.Clone();
            var w = writes.ToArray();
            io.Add(() => _db.SaveGuildMeta(meta));
            io.Add(() =>
            {
                for (int i = 0; i < w.Length; i++) _db.UpdateGuildMemberPosition(gid, w[i].pid, w[i].pos);
            });

            return (GuildView(g), io);
        }).ConfigureAwait(false);

        if (((ResGuild)resp).Code == 0) ScheduleGuildSync();
        return resp;
    }

    private Task<IMessage> GuildSetNoticeAsync(long pid, ReqGuildSetNotice req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            var g = GuildOf(pid);
            if (g == null) return (GuildViewFail(ErrorCode.GuildNotFound, "无公会"), io);
            if (!CanManage(g, pid)) return (GuildViewFail(ErrorCode.NoPermission, "需要会长/副会长"), io);

            string text = (req.Content ?? "").Trim();
            if (text.Length > 100) text = text.Substring(0, 100);

            g.Notice = text;
            Interlocked.Increment(ref _guildOps);

            var meta = g.Clone();
            io.Add(() => _db.SaveGuildMeta(meta));

            return (GuildView(g), io);
        });

    private async Task<IMessage> GuildLeaveAsync(long pid, ReqGuildLeave _)
    {
        var resp = await RunStateAsync(() =>
        {
            var io = new List<Action>();

            var g = GuildOf(pid);
            if (g == null) return (GuildViewFail(ErrorCode.GuildNotFound, "无公会"), io);

            var m = FindMember(g, pid);
            if (m != null) g.Members.Remove(m);

            _playerGuild.Remove(pid);
            _guildVersion++;
            Interlocked.Increment(ref _guildOps);

            long gid = g.Id;

            if (g.Members.Count == 0)
            {
                // 解散
                _guilds.Remove(gid);
                _guildByName.Remove(g.Name);
                _guildApplies.Remove(gid);

                io.Add(() => _db.DeleteGuild(gid));
                return (new ResGuild { Code = 0, Message = "已解散公会" }, io);
            }

            // 会长走了：移交给下一个成员
            if (g.LeaderPid == pid)
            {
                var next = g.Members[0];
                next.Position = 2;
                g.LeaderPid = next.PlayerId;

                var nextSnapshot = next;
                io.Add(() => _db.UpdateGuildMemberPosition(gid, nextSnapshot.PlayerId, 2));
            }

            var meta = g.Clone();
            io.Add(() => _db.SaveGuildMeta(meta));
            io.Add(() => _db.RemoveGuildMember(gid, pid));

            return (GuildView(g), io);
        }).ConfigureAwait(false);

        if (((ResGuild)resp).Code == 0) ScheduleGuildSync();
        return resp;
    }

    private async Task<IMessage> GuildInfoAsync(long pid, ReqGuildInfo req)
    {
        var resp = await _state.RunAsync<IMessage>(() =>
        {
            long gid = req.GuildId > 0 ? req.GuildId
                : (_playerGuild.TryGetValue(pid, out long g) ? g : 0);

            if (gid == 0 || !_guilds.TryGetValue(gid, out var guild))
                return new ResGuild { Code = ErrorCode.GuildNotFound };

            var view = GuildView(guild);
            view.Members = guild.Members.Select(m => new GuildMemberInfo
            {
                PlayerId = m.PlayerId,
                Name = m.Name ?? "",
                Position = m.Position,
                Contribution = m.Contribution,
                Online = _online.Contains(m.PlayerId),
            }).ToArray();

            return view;
        }).ConfigureAwait(false);

        await PatchGuildMemberNamesAsync((ResGuild)resp).ConfigureAwait(false);
        return resp;
    }

    /// <summary>成员名字缺失的批量补齐（1 次 Base RPC），并把名字写回缓存。</summary>
    private async Task PatchGuildMemberNamesAsync(ResGuild view)
    {
        var members = view?.Members;
        if (members == null || members.Length == 0) return;

        List<long> missing = null;
        for (int i = 0; i < members.Length; i++)
        {
            if (!string.IsNullOrEmpty(members[i].Name)) continue;
            (missing ??= new List<long>()).Add(members[i].PlayerId);
        }

        if (missing == null) return;

        var map = await FetchProfilesAsync(missing).ConfigureAwait(false);
        if (map.Count == 0) return;

        for (int i = 0; i < members.Length; i++)
        {
            if (map.TryGetValue(members[i].PlayerId, out var p)) members[i].Name = p.name;
        }
    }

    private IMessage BuildGuildOfPlayer(long targetPid)
    {
        if (targetPid <= 0) return new RpcGuildOfPlayerResp { Code = ErrorCode.InvalidParam };

        if (!_playerGuild.TryGetValue(targetPid, out long gid) || !_guilds.TryGetValue(gid, out var g))
            return new RpcGuildOfPlayerResp { Code = ErrorCode.GuildNotFound };

        byte pos = PositionOf(g, targetPid);
        return new RpcGuildOfPlayerResp { Code = 0, GuildId = gid, GuildName = g.Name, Position = pos == 255 ? (byte)0 : pos };
    }

    // =================================================================
    //  好友
    // =================================================================

    /// <summary>发送好友申请（不再直接双向添加）。</summary>
    private Task<IMessage> FriendApplyAsync(long pid, ReqFriendAdd req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (req.TargetPid <= 0) return ((IMessage)new ResFriend { Code = ErrorCode.InvalidParam, Message = "目标非法" }, io);
            if (req.TargetPid == pid) return ((IMessage)new ResFriend { Code = ErrorCode.InvalidParam, Message = "不能加自己" }, io);

            if (_friends.TryGetValue(pid, out var set) && set.Contains(req.TargetPid))
                return ((IMessage)new ResFriend { Code = 0, Message = "已经是好友" }, io);

            // 对方把我拉黑了：直接拒绝，别让他收到骚扰申请
            if (_blocks.TryGetValue(req.TargetPid, out var blockedByTarget) && blockedByTarget.Contains(pid))
                return ((IMessage)new ResFriend { Code = ErrorCode.NoPermission, Message = "对方已屏蔽" }, io);

            var bucket = GetFriendApplyBucket(req.TargetPid);
            if (bucket.ContainsKey(pid))
                return ((IMessage)new ResFriend { Code = 0, Message = "已申请，等待对方同意" }, io);

            if (bucket.Count >= MaxFriendApplies)
                return ((IMessage)new ResFriend { Code = ErrorCode.SystemErr, Message = "对方申请过多" }, io);

            TryGetName(pid, out string name, out _);

            var apply = new FriendApply
            {
                PlayerId = pid,
                TargetPid = req.TargetPid,
                Name = name ?? (req.Name ?? ""),
                CreatedAt = NowSec(),
            };

            bucket[pid] = apply;
            Interlocked.Increment(ref _friendOps);
            Interlocked.Increment(ref _applyOps);

            io.Add(() => _db.SaveFriendApply(apply));

            // P1：通知对方（走 Chat 推送总线；对方不在线就丢弃）
            long applicant = pid;
            string applicantName = apply.Name ?? "";
            long targetPid = req.TargetPid;
            io.Add(() => NotifyPlayer(targetPid, NotifyKind.FriendApply,
                $"{applicantName} 申请加你为好友", applicant));

            return ((IMessage)new ResFriend { Code = 0, Message = "已发送好友申请" }, io);
        });

    private Task<IMessage> FriendApproveAsync(long pid, ReqFriendApprove req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (req.TargetPid <= 0 || req.TargetPid == pid)
                return ((IMessage)new ResFriend { Code = ErrorCode.InvalidParam }, io);

            var bucket = GetFriendApplyBucket(pid);
            if (!bucket.TryGetValue(req.TargetPid, out var apply))
                return ((IMessage)new ResFriend { Code = ErrorCode.NotFound, Message = "没有这条申请" }, io);

            bucket.Remove(req.TargetPid);

            Interlocked.Increment(ref _applyOps);
            io.Add(() => _db.DeleteFriendApply(req.TargetPid, pid));

            if (!req.Accept)
                return ((IMessage)new ResFriend { Code = 0, Message = "已拒绝" }, io);

            AddFriend(pid, req.TargetPid);
            AddFriend(req.TargetPid, pid);

            // 申请里带的名字回填缓存（对方可能是离线状态，没有上下线通知）
            if (!string.IsNullOrEmpty(apply.Name)) SetName(req.TargetPid, apply.Name, 0);

            Interlocked.Increment(ref _friendOps);

            long me = pid, other = req.TargetPid;
            io.Add(() => _db.AddFriendDb(me, other));
            io.Add(() => _db.AddFriendDb(other, me));

            io.Add(() => NotifyPlayer(other, NotifyKind.FriendAccepted, "你的好友申请已通过", me));

            return ((IMessage)new ResFriend { Code = 0, Message = "已成为好友" }, io);
        });

    private Task<IMessage> FriendApplyListAsync(long pid, ReqFriendApplyList _)
        => _state.RunAsync<IMessage>(() =>
        {
            var bucket = GetFriendApplyBucket(pid);
            var list = new FriendApplyInfo[bucket.Count];
            int i = 0;

            foreach (var a in bucket.Values)
            {
                list[i++] = new FriendApplyInfo
                {
                    PlayerId = a.PlayerId,
                    Name = a.Name ?? "",
                    CreatedAt = a.CreatedAt,
                };
            }

            return new ResFriendApplies { Code = 0, Applies = list };
        });

    private Task<IMessage> FriendRemoveAsync(long pid, ReqFriendRemove req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (_friends.TryGetValue(pid, out var s)) s.Remove(req.TargetPid);
            if (_friends.TryGetValue(req.TargetPid, out var s2)) s2.Remove(pid);

            Interlocked.Increment(ref _friendOps);

            long me = pid, other = req.TargetPid;
            io.Add(() => _db.RemoveFriendDb(me, other));
            io.Add(() => _db.RemoveFriendDb(other, me));

            return ((IMessage)new ResFriend { Code = 0 }, io);
        });

    private async Task<IMessage> FriendListAsync(long pid, ReqFriendList _)
    {
        var resp = await _state.RunAsync<IMessage>(() =>
        {
            if (!_friends.TryGetValue(pid, out var set) || set.Count == 0)
                return new ResFriend { Code = 0, Friends = Array.Empty<FriendInfo>() };

            var list = new List<FriendInfo>(set.Count);

            foreach (long id in set)
            {
                bool hasName = TryGetName(id, out string name, out int level);

                string remark = "";
                if (_remarks.TryGetValue(pid, out var rd) && rd.TryGetValue(id, out var r)) remark = r;

                list.Add(new FriendInfo
                {
                    PlayerId = id,
                    Name = hasName ? name : "",
                    Level = level,
                    Online = _online.Contains(id),
                    Remark = remark,
                });
            }

            return new ResFriend { Code = 0, Friends = list.ToArray() };
        }).ConfigureAwait(false);

        await PatchFriendNamesAsync((ResFriend)resp).ConfigureAwait(false);
        return resp;
    }

    private async Task PatchFriendNamesAsync(ResFriend resp)
    {
        var friends = resp?.Friends;
        if (friends == null || friends.Length == 0) return;

        // 名字或等级缺任一，都算"资料不全"，需要向 Base 补一次
        List<long> missing = null;
        for (int i = 0; i < friends.Length; i++)
        {
            if (!string.IsNullOrEmpty(friends[i].Name) && friends[i].Level > 0) continue;
            (missing ??= new List<long>()).Add(friends[i].PlayerId);
        }

        if (missing == null) return;

        var map = await FetchProfilesAsync(missing).ConfigureAwait(false);
        if (map.Count == 0) return;

        for (int i = 0; i < friends.Length; i++)
        {
            if (!map.TryGetValue(friends[i].PlayerId, out var p)) continue;
            if (string.IsNullOrEmpty(friends[i].Name)) friends[i].Name = p.name;
            if (friends[i].Level <= 0) friends[i].Level = p.level;
        }
    }

    // ---------------- P1：好友备注 / 社交黑名单 ----------------

    private Task<IMessage> FriendRemarkAsync(long pid, ReqFriendRemark req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (req.TargetPid <= 0 || req.TargetPid == pid)
                return ((IMessage)new ResFriend { Code = ErrorCode.InvalidParam, Message = "目标非法" }, io);

            if (!_friends.TryGetValue(pid, out var set) || !set.Contains(req.TargetPid))
                return ((IMessage)new ResFriend { Code = ErrorCode.NotFound, Message = "不是好友" }, io);

            string remark = (req.Remark ?? "").Trim();
            if (remark.Length > 16) remark = remark.Substring(0, 16);

            if (!_remarks.TryGetValue(pid, out var d))
            {
                d = new Dictionary<long, string>();
                _remarks[pid] = d;
            }

            if (string.IsNullOrEmpty(remark)) d.Remove(req.TargetPid);
            else d[req.TargetPid] = remark;

            long me = pid, target = req.TargetPid;
            io.Add(() => _db.SaveFriendRemark(me, target, remark));

            return ((IMessage)new ResFriend { Code = 0, Message = "已保存" }, io);
        });

    private Task<IMessage> FriendBlockAsync(long pid, ReqFriendBlock req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (req.TargetPid <= 0 || req.TargetPid == pid)
                return ((IMessage)new ResFriend { Code = ErrorCode.InvalidParam, Message = "目标非法" }, io);

            if (!_blocks.TryGetValue(pid, out var set))
            {
                set = new HashSet<long>();
                _blocks[pid] = set;
            }

            const int MaxBlocks = 200;

            if (req.Block)
            {
                if (set.Count >= MaxBlocks && !set.Contains(req.TargetPid))
                    return ((IMessage)new ResFriend { Code = ErrorCode.InvalidParam, Message = "黑名单已满" }, io);
                set.Add(req.TargetPid);
            }
            else
            {
                set.Remove(req.TargetPid);
                if (set.Count == 0) _blocks.Remove(pid);
            }

            long me = pid, target = req.TargetPid;
            bool block = req.Block;
            io.Add(() => { if (block) _db.AddSocialBlockDb(me, target); else _db.RemoveSocialBlockDb(me, target); });

            return ((IMessage)new ResFriend { Code = 0, Message = block ? "已拉黑" : "已取消拉黑" }, io);
        });

    private Task<IMessage> FriendBlockListAsync(long pid, ReqFriendBlockList _)
        => _state.RunAsync<IMessage>(() =>
        {
            if (!_blocks.TryGetValue(pid, out var set) || set.Count == 0)
                return new ResSocialBlocks { Code = 0, TargetPids = Array.Empty<long>() };

            var arr = new long[set.Count];
            set.CopyTo(arr);
            return new ResSocialBlocks { Code = 0, TargetPids = arr };
        });

    private void AddFriend(long a, long b)
    {
        if (!_friends.TryGetValue(a, out var set))
        {
            set = new HashSet<long>();
            _friends[a] = set;
        }
        set.Add(b);
    }

    // =================================================================
    //  排行（保持原样：读 Redis，读不到退回内存）
    // =================================================================

    private async Task<IMessage> RankTopAsync(long pid, ReqRankTop req)
    {
        int count = req.Count <= 0 ? 10 : Math.Min(req.Count, 100);

        // 优先 Redis ZSET（多实例共享）；读 Redis 在 handler 线程上做，不进 actor
        if (RedisBus.IsAvailable && TryReadRedisRank(req.Type, count, out var fromRedis))
            return fromRedis;

        return await _state.RunAsync<IMessage>(() => RankTopMemory(req.Type, count)).ConfigureAwait(false);
    }

    private IMessage RankTopMemory(int type, int count)
    {
        var entries = new List<RankEntry>();
        return new ResRank { Code = 0, Entries = entries.ToArray() };
    }

    /// <summary>查我的排名：Redis 一条 ZREVRANK + ZSCORE。读在 handler 线程，不进 actor。</summary>
    private Task<IMessage> RankMyRankAsync(long pid, ReqRankMyRank req)
    {
        int type = req.Type == 2 ? 2 : 1;

        if (!RedisBus.IsAvailable)
            return Task.FromResult<IMessage>(new ResRankMyRank { Code = ErrorCode.SystemErr, Type = type, Message = "排行暂不可用" });

        try
        {
            var key = RedisBus.Key(type == 2 ? "rank:coin" : "rank:level");

            long? rank = RedisBus.Db.SortedSetRank(key, pid, StackExchange.Redis.Order.Descending);
            if (rank == null)
                return Task.FromResult<IMessage>(new ResRankMyRank { Code = ErrorCode.NotFound, Type = type, Message = "未上榜" });

            double? score = RedisBus.Db.SortedSetScore(key, pid);

            return Task.FromResult<IMessage>(new ResRankMyRank
            {
                Code = 0,
                Type = type,
                Rank = (int)rank.Value + 1,
                Score = (long)(score ?? 0),
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"[center] 查我的排名失败：{ex.Message}");
            return Task.FromResult<IMessage>(new ResRankMyRank { Code = ErrorCode.SystemErr, Type = type, Message = "查询失败" });
        }
    }

    private static bool TryReadRedisRank(int type, int count, out ResRank result)
    {
        result = null;

        try
        {
            // P2 跨服榜：type 9 = 跨服等级榜，10 = 跨服金币榜（member 形如 s1:1001）
            bool cross = type >= 9;

            var key = cross
                ? RedisBus.Key(type == 10 ? "cross:rank:coin" : "cross:rank:level")
                : RedisBus.Key(type == 2 ? "rank:coin" : "rank:level");

            var zs = RedisBus.Db.SortedSetRangeByRankWithScores(key, 0, count - 1,
                StackExchange.Redis.Order.Descending);

            if (zs.Length == 0) return false;

            var names = RedisBus.Db.HashGetAll(RedisBus.Key(cross ? "cross:rank:name" : "rank:name"));
            var nameMap = new Dictionary<string, string>();
            foreach (var n in names)
                nameMap[n.Name.ToString()] = n.Value.ToString();

            var entries = new List<RankEntry>();
            int rank = 1;

            foreach (var z in zs)
            {
                string member = (string)z.Element;

                // 跨服：member = "serverId:pid"，本服：member = "pid"
                long rpid;
                if (cross && member.LastIndexOf(':') is int colon && colon > 0)
                    long.TryParse(member.Substring(colon + 1), out rpid);
                else
                    long.TryParse(member, out rpid);

                entries.Add(new RankEntry
                {
                    Rank = rank++,
                    PlayerId = rpid,
                    Name = nameMap.TryGetValue(member, out var nm) ? nm : $"玩家{rpid}",
                    Score = (long)z.Score,
                });
            }

            result = new ResRank { Code = 0, Entries = entries.ToArray() };
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[center] ZREVRANGE 失败，退回内存：{ex.Message}");
            return false;
        }
    }

    // =================================================================
    //  公会成员同步给 Chat
    // =================================================================

    /// <summary>
    /// 把"公会成员全量"分片推给 Chat——Chat 需要 gid→members 才能做公会频道的定向投递。
    /// <para>
    /// 为什么推**全量**而不是增量：成员变更是低频事件，全量省掉"漏一条增量就永久错"的风险；
    /// 分片是因为单次 RPC 的 payload 硬上限 60KB（2000 条 ≈ 28KB）。
    /// </para>
    /// </summary>
    private async Task PushGuildSyncAsync()
    {
        if (Interlocked.Exchange(ref _guildSyncPushing, 1) != 0) return;

        try
        {
            var (version, pairs) = await _state.RunAsync(() =>
            {
                var list = new List<GuildMemberPair>(_playerGuild.Count);
                foreach (var kv in _playerGuild)
                    list.Add(new GuildMemberPair { GuildId = kv.Value, PlayerId = kv.Key });
                return (_guildVersion, list);
            }).ConfigureAwait(false);

            int chunkCount = Math.Max(1, (pairs.Count + GuildSyncChunkSize - 1) / GuildSyncChunkSize);
            var client = RpcClient.For("chat");

            for (int i = 0; i < chunkCount; i++)
            {
                int start = i * GuildSyncChunkSize;
                int len = Math.Min(GuildSyncChunkSize, pairs.Count - start);

                var arr = new GuildMemberPair[Math.Max(0, len)];
                if (len > 0) pairs.CopyTo(start, arr, 0, len);

                var chunk = new RpcGuildSyncChunk
                {
                    Version = version,
                    ChunkIndex = i,
                    ChunkCount = chunkCount,
                    Pairs = arr,
                };

                if (!await client.PostAsync(RpcMethod.ChatGuildSync, chunk).ConfigureAwait(false))
                {
                    Log.Warn($"[center] 公会同步推送给 Chat 失败（第 {i + 1}/{chunkCount} 片），下次重试");
                    return;
                }
            }

            Interlocked.Exchange(ref _lastPushedVersion, version);
            Log.Info($"[center] 公会成员全量已推给 Chat：ver={version} pairs={pairs.Count} chunks={chunkCount}");
        }
        catch (Exception ex)
        {
            Log.Warn($"[center] 公会同步异常：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _guildSyncPushing, 0);
        }
    }

    // =================================================================
    //  队伍（P0：纯内存、队长邀请即入队、最多 5 人）
    // =================================================================

    private Team TeamOf(long pid)
        => _playerTeam.TryGetValue(pid, out long tid) && _teams.TryGetValue(tid, out var t) ? t : null;

    private static ResTeam TeamFail(int code, string message) => new() { Code = code, Message = message ?? "" };

    /// <summary>只在 actor 线程执行。</summary>
    private IMessage BuildTeamView(Team t)
    {
        var list = new TeamMemberInfo[t.Members.Count];

        for (int i = 0; i < t.Members.Count; i++)
        {
            long mpid = t.Members[i];
            bool hasName = TryGetName(mpid, out string name, out int level);

            list[i] = new TeamMemberInfo
            {
                PlayerId = mpid,
                Name = hasName ? name : "",
                Level = level,
                Online = _online.Contains(mpid),
            };
        }

        return new ResTeam { Code = 0, TeamId = t.Id, LeaderPid = t.LeaderPid, Members = list };
    }

    private Task<IMessage> TeamCreateAsync(long pid, ReqTeamCreate _)
        => _state.RunAsync<IMessage>(() =>
        {
            if (_playerTeam.ContainsKey(pid)) return TeamFail(ErrorCode.InvalidState, "已在队伍中");

            var t = new Team { Id = _nextTeamId++, LeaderPid = pid };
            t.Members.Add(pid);

            _teams[t.Id] = t;
            _playerTeam[pid] = t.Id;
            Interlocked.Increment(ref _teamOps);

            return BuildTeamView(t);
        });

    private Task<IMessage> TeamInviteAsync(long pid, ReqTeamInvite req)
        => _state.RunAsync<IMessage>(() =>
        {
            var t = TeamOf(pid);
            if (t == null) return TeamFail(ErrorCode.NotFound, "你不在队伍中");
            if (t.LeaderPid != pid) return TeamFail(ErrorCode.NoPermission, "只有队长能邀请");
            if (req.TargetPid <= 0 || req.TargetPid == pid) return TeamFail(ErrorCode.InvalidParam, "目标非法");
            if (_playerTeam.ContainsKey(req.TargetPid)) return TeamFail(ErrorCode.InvalidState, "对方已在队伍中");
            if (!_online.Contains(req.TargetPid)) return TeamFail(ErrorCode.NotFound, "对方不在线");
            if (t.Members.Count >= MaxTeamMembers) return TeamFail(ErrorCode.InvalidParam, $"队伍已满（{MaxTeamMembers} 人）");

            t.Members.Add(req.TargetPid);
            _playerTeam[req.TargetPid] = t.Id;
            Interlocked.Increment(ref _teamOps);

            return BuildTeamView(t);
        });

    private Task<IMessage> TeamLeaveAsync(long pid, ReqTeamLeave _)
        => _state.RunAsync<IMessage>(() =>
        {
            var t = TeamOf(pid);
            if (t == null) return TeamFail(ErrorCode.NotFound, "你不在队伍中");

            t.Members.Remove(pid);
            _playerTeam.Remove(pid);
            Interlocked.Increment(ref _teamOps);

            if (t.Members.Count == 0)
            {
                _teams.Remove(t.Id);
                return new ResTeam { Code = 0, TeamId = t.Id, Message = "队伍已解散" };
            }

            if (t.LeaderPid == pid) t.LeaderPid = t.Members[0];

            return BuildTeamView(t);
        });

    private Task<IMessage> TeamKickAsync(long pid, ReqTeamKick req)
        => _state.RunAsync<IMessage>(() =>
        {
            var t = TeamOf(pid);
            if (t == null) return TeamFail(ErrorCode.NotFound, "你不在队伍中");
            if (t.LeaderPid != pid) return TeamFail(ErrorCode.NoPermission, "只有队长能踢人");
            if (req.TargetPid == pid) return TeamFail(ErrorCode.InvalidParam, "不能踢自己");
            if (!t.Members.Contains(req.TargetPid)) return TeamFail(ErrorCode.NotFound, "对方不在队伍中");

            t.Members.Remove(req.TargetPid);
            _playerTeam.Remove(req.TargetPid);
            Interlocked.Increment(ref _teamOps);

            return BuildTeamView(t);
        });

    private Task<IMessage> TeamSetLeaderAsync(long pid, ReqTeamSetLeader req)
        => _state.RunAsync<IMessage>(() =>
        {
            var t = TeamOf(pid);
            if (t == null) return TeamFail(ErrorCode.NotFound, "你不在队伍中");
            if (t.LeaderPid != pid) return TeamFail(ErrorCode.NoPermission, "只有队长能转让");
            if (!t.Members.Contains(req.TargetPid)) return TeamFail(ErrorCode.NotFound, "对方不在队伍中");
            if (req.TargetPid == pid) return TeamFail(ErrorCode.InvalidParam, "已经是队长");

            t.LeaderPid = req.TargetPid;
            Interlocked.Increment(ref _teamOps);

            return BuildTeamView(t);
        });

    private async Task<IMessage> TeamInfoAsync(long pid, ReqTeamInfo _)
    {
        var resp = await _state.RunAsync<IMessage>(() =>
        {
            var t = TeamOf(pid);
            return t == null ? (IMessage)TeamFail(ErrorCode.NotFound, "你不在队伍中") : BuildTeamView(t);
        }).ConfigureAwait(false);

        await PatchTeamNamesAsync((ResTeam)resp).ConfigureAwait(false);
        return resp;
    }

    private async Task PatchTeamNamesAsync(ResTeam team)
    {
        var members = team?.Members;
        if (members == null || members.Length == 0) return;

        List<long> missing = null;
        for (int i = 0; i < members.Length; i++)
        {
            if (!string.IsNullOrEmpty(members[i].Name) && members[i].Level > 0) continue;
            (missing ??= new List<long>()).Add(members[i].PlayerId);
        }

        if (missing == null) return;

        var map = await FetchProfilesAsync(missing).ConfigureAwait(false);
        if (map.Count == 0) return;

        for (int i = 0; i < members.Length; i++)
        {
            if (!map.TryGetValue(members[i].PlayerId, out var p)) continue;
            if (string.IsNullOrEmpty(members[i].Name)) members[i].Name = p.name;
            if (members[i].Level <= 0) members[i].Level = p.level;
        }
    }

    private static long NowSec() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static ResGuild GuildViewFail(int code, string message)
        => new() { Code = code, Message = message ?? "" };
}
