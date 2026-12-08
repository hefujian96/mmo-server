using System;
using System.Collections.Generic;
using System.Linq;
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
/// <item>actor 内只改内存（公会树/好友/排行），所以不需要锁，顺序天然确定；</item>
/// <item>DB 写在 actor **之外**、由当前 handler 线程同步执行，**回包前一定落库**——
///       既不让 actor 被 DB 阻塞，也不牺牲持久化（不然崩溃会丢公会记录）；</item>
/// <item>Redis 排行写是"可丢的展示数据"，直接在 handler 线程做，不进 actor。</item>
/// </list>
/// </summary>
public sealed class CenterService : IDisposable
{
    private readonly Dictionary<long, Guild> _guilds = new();
    private readonly Dictionary<long, long> _playerGuild = new();        // pid → gid
    private readonly Dictionary<long, HashSet<long>> _friends = new();  // pid → set
    private readonly Dictionary<long, (int level, long coin, string name)> _ranks = new();

    private readonly HashSet<long> _online = new();

    private long _nextGuildId = 1;

    /// <summary>内存状态线程（禁止 I/O）。</summary>
    private readonly SingleThreadActor _state = new("center-state");

    private readonly GlobalDb _db;
    private readonly RpcServer _rpc;

    public CenterService(string connectionString, int port)
    {
        _db = new GlobalDb(connectionString);
        _rpc = new RpcServer("center", port);

        Register();

        // 公会表预热（好友/排行先不落库）
        _db.LoadGuilds(_guilds, _playerGuild, out long next);
        _nextGuildId = next;
    }

    public void Start() => _rpc.Start();

    public void Dispose()
    {
        _rpc.Dispose();
        _state.Dispose();
    }

    public string Stats => $"stateQ={_state.Depth}";

    // =================================================================
    //  注册
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.GuildCreate, env => GlobalRpc.HandleAsync<ReqGuildCreate>(env, GuildCreateAsync));
        _rpc.Register(RpcMethod.GuildApply, env => GlobalRpc.HandleAsync<ReqGuildJoin>(env, GuildJoinAsync));
        _rpc.Register(RpcMethod.GuildLeave, env => GlobalRpc.HandleAsync<ReqGuildLeave>(env, GuildLeaveAsync));
        _rpc.Register(RpcMethod.GuildInfo, env => GlobalRpc.HandleAsync<ReqGuildInfo>(env, GuildInfoAsync));

        _rpc.Register(RpcMethod.FriendAdd, env => GlobalRpc.HandleAsync<ReqFriendAdd>(env, FriendAddAsync));
        _rpc.Register(RpcMethod.FriendRemove, env => GlobalRpc.HandleAsync<ReqFriendRemove>(env, FriendRemoveAsync));
        _rpc.Register(RpcMethod.FriendList, env => GlobalRpc.HandleAsync<ReqFriendList>(env, FriendListAsync));

        _rpc.Register(RpcMethod.RankTop, env => GlobalRpc.HandleAsync<ReqRankTop>(env, RankTopAsync));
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
            catch (Exception ex) { Log.Error("[center] 落库失败", ex); }
        }

        return resp;
    }

    // =================================================================
    //  在线状态（好友列表用）
    // =================================================================

    public void SetOnline(long pid, bool online) => _state.Post(() =>
    {
        if (online) _online.Add(pid);
        else _online.Remove(pid);
    });

    // =================================================================
    //  排行写入（由 Base/网关调用）
    // =================================================================

    public void UpdateRank(long pid, string name, int level, long coin)
    {
        _state.Post(() => _ranks[pid] = (level, coin, name));

        if (!RedisBus.IsAvailable) return;

        try
        {
            RedisBus.Db.SortedSetAdd(RedisBus.Key("rank:level"), pid, level);
            RedisBus.Db.SortedSetAdd(RedisBus.Key("rank:coin"), pid, coin);
            RedisBus.Db.HashSet(RedisBus.Key("rank:name"), pid, name ?? $"玩家{pid}");
        }
        catch (Exception ex) { Log.Warn($"[center] ZADD 失败：{ex.Message}"); }
    }

    // =================================================================
    //  公会
    // =================================================================

    private Task<IMessage> GuildCreateAsync(long pid, ReqGuildCreate req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (string.IsNullOrWhiteSpace(req.Name))
                return (new ResGuild { Code = ErrorCode.InvalidParam, Message = "名字为空" }, io);

            if (_playerGuild.ContainsKey(pid))
                return (new ResGuild { Code = ErrorCode.AlreadyInGuild, Message = "已在公会" }, io);

            if (_guilds.Values.Any(g => g.Name == req.Name))
                return (new ResGuild { Code = ErrorCode.InvalidParam, Message = "重名" }, io);

            var g = new Guild
            {
                Id = _nextGuildId++,
                Name = req.Name,
                LeaderPid = pid,
                Members = { new GuildMember { PlayerId = pid, Name = "会长", Position = 2 } },
            };

            _guilds[g.Id] = g;
            _playerGuild[pid] = g.Id;
            io.Add(() => _db.SaveGuild(g.Clone()));

            return (new ResGuild { Code = 0, GuildId = g.Id, Name = g.Name, Level = g.Level, LeaderPid = pid }, io);
        });

    private Task<IMessage> GuildJoinAsync(long pid, ReqGuildJoin req)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (_playerGuild.ContainsKey(pid)) return (new ResGuild { Code = ErrorCode.AlreadyInGuild }, io);
            if (!_guilds.TryGetValue(req.GuildId, out var g)) return (new ResGuild { Code = ErrorCode.GuildNotFound }, io);

            // 简化：直接加入（guild_apply 表存在，申请/审批流程未实现）
            g.Members.Add(new GuildMember { PlayerId = pid, Name = "成员", Position = 0 });
            _playerGuild[pid] = g.Id;
            io.Add(() => _db.SaveGuild(g.Clone()));

            return (new ResGuild { Code = 0, GuildId = g.Id, Name = g.Name, Level = g.Level }, io);
        });

    private Task<IMessage> GuildLeaveAsync(long pid, ReqGuildLeave _)
        => RunStateAsync(() =>
        {
            var io = new List<Action>();

            if (!_playerGuild.TryGetValue(pid, out long gid)) return (new ResGuild { Code = ErrorCode.GuildNotFound }, io);
            if (!_guilds.TryGetValue(gid, out var g)) return (new ResGuild { Code = ErrorCode.GuildNotFound }, io);

            g.Members.RemoveAll(m => m.PlayerId == pid);
            _playerGuild.Remove(pid);

            if (g.LeaderPid == pid)
            {
                if (g.Members.Count == 0)
                {
                    _guilds.Remove(gid);
                    io.Add(() => _db.DeleteGuild(gid));
                    return (new ResGuild { Code = 0 }, io);
                }

                g.LeaderPid = g.Members[0].PlayerId;
                g.Members[0].Position = 2;
            }

            io.Add(() => _db.SaveGuild(g.Clone()));
            return (new ResGuild { Code = 0, GuildId = gid }, io);
        });

    private Task<IMessage> GuildInfoAsync(long pid, ReqGuildInfo req)
        => _state.RunAsync<IMessage>(() =>
        {
            long gid = req.GuildId > 0
                ? req.GuildId
                : (_playerGuild.TryGetValue(pid, out long g) ? g : 0);

            if (gid == 0 || !_guilds.TryGetValue(gid, out var guild))
                return new ResGuild { Code = ErrorCode.GuildNotFound };

            return new ResGuild
            {
                Code = 0,
                GuildId = guild.Id,
                Name = guild.Name,
                Level = guild.Level,
                LeaderPid = guild.LeaderPid,
                Members = guild.Members.Select(m => new GuildMemberInfo
                {
                    PlayerId = m.PlayerId,
                    Name = m.Name,
                    Position = m.Position,
                    Contribution = m.Contribution,
                }).ToArray(),
            };
        });

    // =================================================================
    //  好友
    // =================================================================

    private Task<IMessage> FriendAddAsync(long pid, ReqFriendAdd req)
    {
        if (pid == req.TargetPid)
            return Task.FromResult<IMessage>(new ResFriend { Code = ErrorCode.InvalidParam, Message = "不能加自己" });

        return _state.RunAsync<IMessage>(() =>
        {
            AddFriend(pid, req.TargetPid);
            AddFriend(req.TargetPid, pid);       // 双向
            return new ResFriend { Code = 0 };
        });
    }

    private void AddFriend(long a, long b)
    {
        if (!_friends.TryGetValue(a, out var set))
        {
            set = new HashSet<long>();
            _friends[a] = set;
        }
        set.Add(b);
    }

    private Task<IMessage> FriendRemoveAsync(long pid, ReqFriendRemove req)
        => _state.RunAsync<IMessage>(() =>
        {
            if (_friends.TryGetValue(pid, out var s)) s.Remove(req.TargetPid);
            if (_friends.TryGetValue(req.TargetPid, out var s2)) s2.Remove(pid);
            return new ResFriend { Code = 0 };
        });

    private Task<IMessage> FriendListAsync(long pid, ReqFriendList _)
        => _state.RunAsync<IMessage>(() =>
        {
            if (!_friends.TryGetValue(pid, out var set))
                return new ResFriend { Code = 0, Friends = Array.Empty<FriendInfo>() };

            return new ResFriend
            {
                Code = 0,
                Friends = set.Select(id => new FriendInfo
                {
                    PlayerId = id,
                    Name = $"玩家{id}",
                    Online = _online.Contains(id),
                }).ToArray(),
            };
        });

    // =================================================================
    //  排行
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
        var ordered = type == 2
            ? _ranks.OrderByDescending(kv => kv.Value.coin)
            : _ranks.OrderByDescending(kv => kv.Value.level).ThenByDescending(kv => kv.Value.coin);

        var list = new List<RankEntry>();
        int rank = 1;

        foreach (var kv in ordered.Take(count))
        {
            list.Add(new RankEntry
            {
                Rank = rank++,
                PlayerId = kv.Key,
                Name = kv.Value.name,
                Score = type == 2 ? kv.Value.coin : kv.Value.level,
            });
        }

        return new ResRank { Code = 0, Entries = list.ToArray() };
    }

    private static bool TryReadRedisRank(int type, int count, out ResRank result)
    {
        result = null;

        try
        {
            var key = RedisBus.Key(type == 2 ? "rank:coin" : "rank:level");
            var zs = RedisBus.Db.SortedSetRangeByRankWithScores(key, 0, count - 1,
                StackExchange.Redis.Order.Descending);

            if (zs.Length == 0) return false;

            var names = RedisBus.Db.HashGetAll(RedisBus.Key("rank:name"));
            var nameMap = new Dictionary<long, string>();
            foreach (var n in names)
                if (long.TryParse(n.Name.ToString(), out long np)) nameMap[np] = n.Value.ToString();

            var entries = new List<RankEntry>();
            int rank = 1;

            foreach (var z in zs)
            {
                long rpid = (long)z.Element;
                entries.Add(new RankEntry
                {
                    Rank = rank++,
                    PlayerId = rpid,
                    Name = nameMap.TryGetValue(rpid, out var nm) ? nm : $"玩家{rpid}",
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
}
