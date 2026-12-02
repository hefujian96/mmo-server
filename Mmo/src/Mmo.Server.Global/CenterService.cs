using System;
using System.Collections.Generic;
using System.Linq;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Redis;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

/// <summary>
/// Center 服务（M4/M5）：**公会 / 好友 / 排行**。
/// <para>
/// 独立进程，RPC 服务名 <c>center</c>。
/// 不碰拍卖、邮件、聊天——那些是 Trade / Chat 的事。
/// </para>
/// <para>
/// 排行优先用 Redis ZSET（多实例共享）；Redis 不可用时退回内存排序。
/// </para>
/// </summary>
public sealed class CenterService : IDisposable
{
    private readonly object _lock = new();

    private readonly Dictionary<long, Guild> _guilds = new();
    private readonly Dictionary<long, long> _playerGuild = new();        // pid → gid
    private readonly Dictionary<long, HashSet<long>> _friends = new();  // pid → set
    private readonly Dictionary<long, (int level, long coin, string name)> _ranks = new();

    private readonly HashSet<long> _online = new();

    private long _nextGuildId = 1;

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

    public void Dispose() => _rpc.Dispose();

    // =================================================================
    //  注册
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.GuildCreate, env => GlobalRpc.Handle<ReqGuildCreate>(env, GuildCreate));
        _rpc.Register(RpcMethod.GuildApply, env => GlobalRpc.Handle<ReqGuildJoin>(env, GuildJoin));
        _rpc.Register(RpcMethod.GuildLeave, env => GlobalRpc.Handle<ReqGuildLeave>(env, GuildLeave));
        _rpc.Register(RpcMethod.GuildInfo, env => GlobalRpc.Handle<ReqGuildInfo>(env, GuildInfo));

        _rpc.Register(RpcMethod.FriendAdd, env => GlobalRpc.Handle<ReqFriendAdd>(env, FriendAdd));
        _rpc.Register(RpcMethod.FriendRemove, env => GlobalRpc.Handle<ReqFriendRemove>(env, FriendRemove));
        _rpc.Register(RpcMethod.FriendList, env => GlobalRpc.Handle<ReqFriendList>(env, FriendList));

        _rpc.Register(RpcMethod.RankTop, env => GlobalRpc.Handle<ReqRankTop>(env, RankTop));
    }

    // =================================================================
    //  在线状态（好友列表用）
    // =================================================================

    public void SetOnline(long pid, bool online)
    {
        lock (_lock)
        {
            if (online) _online.Add(pid);
            else _online.Remove(pid);
        }
    }

    // =================================================================
    //  排行写入（由 Base/网关调用）
    // =================================================================

    public void UpdateRank(long pid, string name, int level, long coin)
    {
        lock (_lock) { _ranks[pid] = (level, coin, name); }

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

    private IMessage GuildCreate(long pid, ReqGuildCreate req)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(req.Name))
                return new ResGuild { Code = ErrorCode.InvalidParam, Message = "名字为空" };

            if (_playerGuild.ContainsKey(pid))
                return new ResGuild { Code = ErrorCode.AlreadyInGuild, Message = "已在公会" };

            if (_guilds.Values.Any(g => g.Name == req.Name))
                return new ResGuild { Code = ErrorCode.InvalidParam, Message = "重名" };

            var g = new Guild
            {
                Id = _nextGuildId++,
                Name = req.Name,
                LeaderPid = pid,
                Members = { new GuildMember { PlayerId = pid, Name = "会长", Position = 2 } },
            };

            _guilds[g.Id] = g;
            _playerGuild[pid] = g.Id;
            _db.SaveGuild(g);

            return new ResGuild { Code = 0, GuildId = g.Id, Name = g.Name, Level = g.Level, LeaderPid = pid };
        }
    }

    private IMessage GuildJoin(long pid, ReqGuildJoin req)
    {
        lock (_lock)
        {
            if (_playerGuild.ContainsKey(pid)) return new ResGuild { Code = ErrorCode.AlreadyInGuild };
            if (!_guilds.TryGetValue(req.GuildId, out var g)) return new ResGuild { Code = ErrorCode.GuildNotFound };

            // M4 简化：直接加入（schema 里有 guild_apply 表，申请/审批流程未实现）
            g.Members.Add(new GuildMember { PlayerId = pid, Name = "成员", Position = 0 });
            _playerGuild[pid] = g.Id;
            _db.SaveGuild(g);

            return new ResGuild { Code = 0, GuildId = g.Id, Name = g.Name, Level = g.Level };
        }
    }

    private IMessage GuildLeave(long pid, ReqGuildLeave _)
    {
        lock (_lock)
        {
            if (!_playerGuild.TryGetValue(pid, out long gid)) return new ResGuild { Code = ErrorCode.GuildNotFound };
            if (!_guilds.TryGetValue(gid, out var g)) return new ResGuild { Code = ErrorCode.GuildNotFound };

            g.Members.RemoveAll(m => m.PlayerId == pid);
            _playerGuild.Remove(pid);

            if (g.LeaderPid == pid)
            {
                if (g.Members.Count == 0)
                {
                    _guilds.Remove(gid);
                    _db.DeleteGuild(gid);
                    return new ResGuild { Code = 0 };
                }

                g.LeaderPid = g.Members[0].PlayerId;
                g.Members[0].Position = 2;
            }

            _db.SaveGuild(g);
            return new ResGuild { Code = 0, GuildId = gid };
        }
    }

    private IMessage GuildInfo(long pid, ReqGuildInfo req)
    {
        lock (_lock)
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
        }
    }

    // =================================================================
    //  好友
    // =================================================================

    private IMessage FriendAdd(long pid, ReqFriendAdd req)
    {
        if (pid == req.TargetPid)
            return new ResFriend { Code = ErrorCode.InvalidParam, Message = "不能加自己" };

        lock (_lock)
        {
            AddFriend(pid, req.TargetPid);
            AddFriend(req.TargetPid, pid);       // 双向
            return new ResFriend { Code = 0 };
        }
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

    private IMessage FriendRemove(long pid, ReqFriendRemove req)
    {
        lock (_lock)
        {
            if (_friends.TryGetValue(pid, out var s)) s.Remove(req.TargetPid);
            if (_friends.TryGetValue(req.TargetPid, out var s2)) s2.Remove(pid);
            return new ResFriend { Code = 0 };
        }
    }

    private IMessage FriendList(long pid, ReqFriendList _)
    {
        lock (_lock)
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
        }
    }

    // =================================================================
    //  排行
    // =================================================================

    private IMessage RankTop(long pid, ReqRankTop req)
    {
        int count = req.Count <= 0 ? 10 : Math.Min(req.Count, 100);

        // 优先 Redis ZSET（多实例共享），不可用/为空退回内存
        if (RedisBus.IsAvailable && TryReadRedisRank(req.Type, count, out var fromRedis))
            return fromRedis;

        lock (_lock)
        {
            var ordered = req.Type == 2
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
                    Score = req.Type == 2 ? kv.Value.coin : kv.Value.level,
                });
            }

            return new ResRank { Code = 0, Entries = list.ToArray() };
        }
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
