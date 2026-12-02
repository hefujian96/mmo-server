using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using MySqlConnector;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using ProtoBuf;
using Mmo.Shared.Redis;

namespace Mmo.Server.Global;

// =====================================================================
//  内存模型
// =====================================================================

public sealed class Guild
{
    public long Id;
    public string Name;
    public int Level = 1;
    public long LeaderPid;
    public readonly List<GuildMember> Members = new();
    public string Notice = "";
}

public sealed class GuildMember
{
    public long PlayerId;
    public string Name;
    public byte Position;      // 0 成员 1 副会长 2 会长
    public long Contribution;
}

public sealed class Auction
{
    public long Id;
    public long SellerPid;
    public long InstanceId;
    public int Tid;
    public int Num;
    public long Price;
    public byte Status;        // 0 在售 1 已售 2 下架 3 过期
    public long ExpireAt;
}

public sealed class Mail
{
    public long Id;
    public long ToPid;
    public long FromPid;
    public string Title;
    public string Content;
    public long Coin;
    public int ItemTid;
    public int ItemNum;
    public long InstanceId;
    public byte Status;        // 0 未读 1 已读 2 已领
    public long CreatedAt;
    public long ExpireAt;
}

public sealed class ChatLineRec
{
    public long FromPid;
    public string FromName = "";
    public byte Channel;
    public string Content = "";
    public long CreatedAt;
}

/// <summary>
/// 全局服务（M4）：公会 / 好友 / 排行 / 拍卖 / 邮件 / 聊天。
/// <para>
/// 三个 RpcServer（center / trade / chat）分别监听不同端口，
/// 但**共享同一份内存状态与同一个仓库**——这是为了在一台机器上可测试。
/// 真正拆分时把这三个类分别搬到独立进程即可，RPC 接口不用改。
/// </para>
/// </summary>
/// <summary>本进程要承载哪几个全局服务。M5-3 起每个进程只跑一个。</summary>
[Flags]
public enum GlobalMode
{
    Center = 1,
    Trade = 2,
    Chat = 4,
    All = Center | Trade | Chat,
}

public sealed class GlobalService : IDisposable
{
    private readonly object _lock = new();

    private readonly Dictionary<long, Guild> _guilds = new();
    private readonly Dictionary<long, long> _playerGuild = new();     // pid → gid
    private readonly Dictionary<long, HashSet<long>> _friends = new(); // pid → set
    private readonly Dictionary<long, Auction> _auctions = new();
    private readonly Dictionary<long, Mail> _mails = new();
    private readonly Dictionary<long, List<ChatLineRec>> _chats = new();
    private readonly List<ChatLineRec> _world = new();

    private long _nextGuildId = 1;
    private long _nextAuctionId = 1;
    private long _nextMailId = 1;

    /// <summary>在线玩家（用于好友在线状态 / 聊天推送）。由网关更新。</summary>
    private readonly HashSet<long> _online = new();

    private readonly string _cs;
    private readonly GlobalMode _mode;
    private readonly RpcServer _center;
    private readonly RpcServer _trade;
    private readonly RpcServer _chat;

    public GlobalService(string connectionString, int centerPort, int tradePort, int chatPort,
                         GlobalMode mode = GlobalMode.All)
    {
        _cs = connectionString;
        _mode = mode;

        // 只创建本进程负责的服务——不用的服务连 RpcServer 都不建
        if (mode.HasFlag(GlobalMode.Center)) _center = new RpcServer("center", centerPort);
        if (mode.HasFlag(GlobalMode.Trade))  _trade  = new RpcServer("trade", tradePort);
        if (mode.HasFlag(GlobalMode.Chat))   _chat   = new RpcServer("chat", chatPort);

        RegisterAll();

        // 只有 Center 需要预热公会表；Trade 的拍卖/邮件按需查库
        if (mode.HasFlag(GlobalMode.Center)) LoadFromDb();
    }

    public void Start()
    {
        _center?.Start();
        _trade?.Start();
        _chat?.Start();
    }

    public void SetOnline(long pid, bool online)
    {
        lock (_lock)
        {
            if (online) _online.Add(pid);
            else _online.Remove(pid);
        }
    }

    // =================================================================
    //  方法注册
    // =================================================================

    private void RegisterAll()
    {
        _center?.Register(RpcMethod.GuildCreate, req => Handle(req, Req<ReqGuildCreate>(), GuildCreate));
        _center?.Register(RpcMethod.GuildApply, req => Handle(req, Req<ReqGuildJoin>(), GuildJoin));
        _center?.Register(RpcMethod.GuildLeave, req => Handle(req, Req<ReqGuildLeave>(), GuildLeave));
        _center?.Register(RpcMethod.GuildInfo, req => Handle(req, Req<ReqGuildInfo>(), GuildInfo));

        _center?.Register(RpcMethod.FriendAdd, req => Handle(req, Req<ReqFriendAdd>(), FriendAdd));
        _center?.Register(RpcMethod.FriendRemove, req => Handle(req, Req<ReqFriendRemove>(), FriendRemove));
        _center?.Register(RpcMethod.FriendList, req => Handle(req, Req<ReqFriendList>(), FriendList));

        _center?.Register(RpcMethod.RankTop, req => Handle(req, Req<ReqRankTop>(), RankTop));

        _trade?.Register(RpcMethod.AuctionList, req => Handle(req, Req<ReqAuctionList>(), AuctionList));
        _trade?.Register(RpcMethod.AuctionSell, req => Handle(req, Req<ReqAuctionSell>(), AuctionSell));
        _trade?.Register(RpcMethod.AuctionBuy, req => Handle(req, Req<ReqAuctionBuy>(), AuctionBuy));
        _trade?.Register(RpcMethod.AuctionCancel, req => Handle(req, Req<ReqAuctionCancel>(), AuctionCancel));

        _trade?.Register(RpcMethod.MailList, req => Handle(req, Req<ReqMailList>(), MailList));
        _trade?.Register(RpcMethod.MailClaim, req => Handle(req, Req<ReqMailClaim>(), MailClaim));
        _trade?.Register(RpcMethod.MailSend, req => Handle(req, Req<ReqMailSend>(), MailSend));

        _chat?.Register(RpcMethod.ChatSend, req => Handle(req, Req<ReqChatSend>(), ChatSend));
        _chat?.Register(RpcMethod.ChatHistory, req => Handle(req, Req<ReqChatHistory>(), ChatHistory));
    }

    /// <summary>反序列化请求（玩家 id 编码在 OpId 前缀里，形如 "pid:123"）。</summary>
    private static T Req<T>() where T : class, IMessage, new() => new();

    private static long PidOf(RpcEnvelope env)
    {
        // OpId 约定："pid:123|op:xxx"
        var s = env.OpId ?? "";
        int i = s.IndexOf("pid:", StringComparison.Ordinal);
        if (i < 0) return 0;
        int start = i + 4, end = start;
        while (end < s.Length && char.IsDigit(s[end])) end++;
        return long.TryParse(s.AsSpan(start, end - start), out long v) ? v : 0;
    }

    private delegate IMessage Handler<T>(long pid, T req) where T : IMessage;

    private static RpcEnvelope Handle<T>(RpcEnvelope env, T _, Handler<T> handler) where T : class, IMessage, new()
    {
        long pid = PidOf(env);
        var req = Deserialize<T>(env.Payload);

        IMessage resp;
        try { resp = handler(pid, req); }
        catch (Exception ex)
        {
            Log.Error("[global] handler failed", ex);
            return new RpcEnvelope { Code = 500, Error = ex.Message };
        }

        return new RpcEnvelope { Code = 0, Payload = Serialize(resp) };
    }

    private static T Deserialize<T>(byte[] payload) where T : class, IMessage, new()
    {
        if (payload == null || payload.Length == 0) return new T();
        using var ms = new System.IO.MemoryStream(payload);
        return Serializer.Deserialize<T>(ms);
    }

    private static byte[] Serialize(IMessage msg)
    {
        if (msg == null) return Array.Empty<byte>();
        using var ms = new System.IO.MemoryStream();
        Serializer.Serialize(ms, msg);
        return ms.ToArray();
    }

    // =================================================================
    //  公会
    // =================================================================

    private IMessage GuildCreate(long pid, ReqGuildCreate req)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(req.Name)) return new ResGuild { Code = ErrorCode.InvalidParam, Message = "名字为空" };
            if (_playerGuild.ContainsKey(pid)) return new ResGuild { Code = ErrorCode.AlreadyInGuild, Message = "已在公会" };
            if (_guilds.Values.Any(g => g.Name == req.Name)) return new ResGuild { Code = ErrorCode.InvalidParam, Message = "重名" };

            var g = new Guild
            {
                Id = _nextGuildId++,
                Name = req.Name,
                LeaderPid = pid,
                Members = { new GuildMember { PlayerId = pid, Name = "会长", Position = 2 } },
            };

            _guilds[g.Id] = g;
            _playerGuild[pid] = g.Id;
            SaveGuild(g);

            return new ResGuild { Code = 0, GuildId = g.Id, Name = g.Name, Level = g.Level, LeaderPid = pid };
        }
    }

    private IMessage GuildJoin(long pid, ReqGuildJoin req)
    {
        lock (_lock)
        {
            if (_playerGuild.ContainsKey(pid)) return new ResGuild { Code = ErrorCode.AlreadyInGuild };
            if (!_guilds.TryGetValue(req.GuildId, out var g)) return new ResGuild { Code = ErrorCode.GuildNotFound };

            // M4 简化：直接加入（设计里的申请/审批流程见 schema 的 guild_apply）
            g.Members.Add(new GuildMember { PlayerId = pid, Name = "成员", Position = 0 });
            _playerGuild[pid] = g.Id;
            SaveGuild(g);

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
                if (g.Members.Count == 0) { _guilds.Remove(gid); DeleteGuild(gid); return new ResGuild { Code = 0 }; }
                g.LeaderPid = g.Members[0].PlayerId;
                g.Members[0].Position = 2;
            }

            SaveGuild(g);
            return new ResGuild { Code = 0, GuildId = gid };
        }
    }

    private IMessage GuildInfo(long pid, ReqGuildInfo req)
    {
        lock (_lock)
        {
            long gid = req.GuildId > 0 ? req.GuildId : (_playerGuild.TryGetValue(pid, out long g) ? g : 0);
            if (gid == 0 || !_guilds.TryGetValue(gid, out var guild)) return new ResGuild { Code = ErrorCode.GuildNotFound };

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
        if (pid == req.TargetPid) return new ResFriend { Code = ErrorCode.InvalidParam, Message = "不能加自己" };

        lock (_lock)
        {
            AddFriend(pid, req.TargetPid);
            AddFriend(req.TargetPid, pid);       // 双向
            return new ResFriend { Code = 0 };
        }
    }

    private void AddFriend(long a, long b)
    {
        if (!_friends.TryGetValue(a, out var set)) { set = new HashSet<long>(); _friends[a] = set; }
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
    //  排行（M4 用内存排序；规模大时换 Redis ZSET）
    // =================================================================

    private readonly Dictionary<long, (int level, long coin, string name)> _ranks = new();

    public void UpdateRank(long pid, string name, int level, long coin)
    {
        lock (_lock) { _ranks[pid] = (level, coin, name); }

        // 同步到 Redis ZSET（多实例共享排行；Redis 不可用时纯内存也能用）
        if (!RedisBus.IsAvailable) return;

        try
        {
            RedisBus.Db.SortedSetAdd(RedisBus.Key("rank:level"), pid, level);
            RedisBus.Db.SortedSetAdd(RedisBus.Key("rank:coin"), pid, coin);
            RedisBus.Db.HashSet(RedisBus.Key("rank:name"), pid, name ?? $"玩家{pid}");
        }
        catch (Exception ex) { Log.Warn($"[rank] ZADD 失败：{ex.Message}"); }
    }

    private IMessage RankTop(long pid, ReqRankTop req)
    {
        int count = req.Count <= 0 ? 10 : Math.Min(req.Count, 100);

        lock (_lock)
        {
            // 优先读 Redis ZSET；不可用/为空则退回内存排序
            if (RedisBus.IsAvailable)
            {
                try
                {
                    var key = RedisBus.Key(req.Type == 2 ? "rank:coin" : "rank:level");
                    var zs = RedisBus.Db.SortedSetRangeByRankWithScores(key, 0, count - 1, StackExchange.Redis.Order.Descending);

                    if (zs.Length > 0)
                    {
                        var names = RedisBus.Db.HashGetAll(RedisBus.Key("rank:name"));
                        var nameMap = new Dictionary<long, string>();
                        foreach (var n in names)
                            if (long.TryParse(n.Name.ToString(), out long np)) nameMap[np] = n.Value.ToString();

                        var cached = new List<RankEntry>();
                        int rk = 1;

                        foreach (var z in zs)
                        {
                            long rpid = (long)z.Element;
                            cached.Add(new RankEntry
                            {
                                Rank = rk++,
                                PlayerId = rpid,
                                Name = nameMap.TryGetValue(rpid, out var nm) ? nm : $"玩家{rpid}",
                                Score = (long)z.Score,
                            });
                        }

                        return new ResRank { Code = 0, Entries = cached.ToArray() };
                    }
                }
                catch (Exception ex) { Log.Warn($"[rank] ZREVRANGE 失败，退回内存：{ex.Message}"); }
            }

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

    // =================================================================
    //  拍卖
    // =================================================================

    private IMessage AuctionList(long pid, ReqAuctionList req)
    {
        int page = req.Page <= 0 ? 1 : req.Page;
        int size = req.PageSize <= 0 ? 20 : Math.Min(req.PageSize, 100);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        lock (_lock)
        {
            var list = _auctions.Values
                .Where(a => a.Status == 0 && a.ExpireAt > now)
                .OrderBy(a => a.Price)
                .Skip((page - 1) * size)
                .Take(size)
                .Select(a => new AuctionItem
                {
                    AuctionId = a.Id,
                    SellerPid = a.SellerPid,
                    InstanceId = a.InstanceId,
                    Tid = a.Tid,
                    Num = a.Num,
                    Price = a.Price,
                    ExpireAt = a.ExpireAt,
                })
                .ToArray();

            return new ResAuction { Code = 0, Items = list };
        }
    }

    /// <summary>调 Base 的 RPC（Trade 不直接碰资产）。</summary>
    private static RpcEnvelope CallBase(RpcMethod method, IMessage req, long pid)
    {
        try
        {
            return RpcClient.For("base")
                .CallAsync(method, req, 3000, idempotent: false,
                           opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()))
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Error($"[trade] 调 Base {method} 失败", ex);
            return new RpcEnvelope { Code = ErrorCode.SystemErr };
        }
    }

    private IMessage AuctionSell(long pid, ReqAuctionSell req)
    {
        if (req.Price <= 0) return new ResAuction { Code = ErrorCode.InvalidParam, Message = "价格非法" };

        // 托管：物品从卖家背包原子扣走（在 Base 里完成，Trade 不碰资产）
        var escrowResp = CallBase(RpcMethod.EscrowItem, new RpcEscrowReq { InstanceId = req.InstanceId }, pid);
        var escrow = RpcCodec.Deserialize<RpcEscrowResp>(escrowResp.Payload);

        if (escrowResp.Code != 0 || escrow.Code != 0)
        {
            int code = escrow.Code != 0 ? escrow.Code : escrowResp.Code;
            Log.Warn($"[trade] 托管失败 pid={pid} inst={req.InstanceId} code={code}");
            return new ResAuction { Code = code, Message = "上架失败" };
        }

        int escrowTid = escrow.Tid;
        int escrowNum = escrow.Num;

        lock (_lock)
        {
            var a = new Auction
            {
                Id = _nextAuctionId++,
                SellerPid = pid,
                InstanceId = req.InstanceId,
                Tid = escrowTid,
                Num = escrowNum <= 0 ? 1 : escrowNum,
                Price = req.Price,
                Status = 0,
                ExpireAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 48 * 3600,
            };

            _auctions[a.Id] = a;
            SaveAuction(a);
            return new ResAuction { Code = 0, AuctionId = a.Id };
        }
    }

    private IMessage AuctionBuy(long pid, ReqAuctionBuy req)
    {
        // 分布式锁：多实例部署时防止同一件拍卖被并发买走。
        // Redis 不可用时 RedisLock 降级为"直接放行"，靠下面的状态检查兜底。
        string lockToken = RedisLock.Acquire($"auction:{req.AuctionId}", TimeSpan.FromSeconds(5));
        if (lockToken == null)
            return new ResAuction { Code = ErrorCode.AuctionSold, Message = "正在被其他玩家购买" };

        try
        {
            lock (_lock)
            {
            if (!_auctions.TryGetValue(req.AuctionId, out var a)) return new ResAuction { Code = ErrorCode.NotFound };
            if (a.Status != 0) return new ResAuction { Code = ErrorCode.AuctionSold };
            if (a.SellerPid == pid) return new ResAuction { Code = ErrorCode.InvalidParam, Message = "不能买自己的" };

            a.Status = 1;
            SaveAuction(a);

            // 托管模式：上架时物品已从卖家扣走，成交后
            //   买家 → 邮件收物品
            //   卖家 → 邮件收钱（扣 5% 税）
            long income = a.Price - a.Price * 5 / 100;
            SendMailInternal(a.SellerPid, 0, "拍卖成交", $"你的物品已售出", income, 0, 0, 0);
            SendMailInternal(pid, a.SellerPid, "拍卖购得", $"你买下了 {a.Price} 金币的物品", 0, a.Tid, a.Num, a.InstanceId);

            Log.Info($"[trade] auction {a.Id} sold: seller={a.SellerPid} buyer={pid} price={a.Price} tax={a.Price - income}");

            return new ResAuction { Code = 0, AuctionId = a.Id };
            }
        }
        finally
        {
            RedisLock.Release($"auction:{req.AuctionId}", lockToken);
        }
    }

    private IMessage AuctionCancel(long pid, ReqAuctionCancel req)
    {
        lock (_lock)
        {
            if (!_auctions.TryGetValue(req.AuctionId, out var a)) return new ResAuction { Code = ErrorCode.NotFound };
            if (a.SellerPid != pid) return new ResAuction { Code = ErrorCode.NoPermission };
            if (a.Status != 0) return new ResAuction { Code = ErrorCode.AuctionSold };

            a.Status = 2;
            SaveAuction(a);

            // 下架：把托管的东西寄回卖家
            SendMailInternal(a.SellerPid, 0, "拍卖下架", "物品已退回", 0, a.Tid, a.Num, a.InstanceId);

            return new ResAuction { Code = 0, AuctionId = a.Id };
        }
    }

    // =================================================================
    //  邮件
    // =================================================================

    private IMessage MailList(long pid, ReqMailList _)
    {
        lock (_lock)
        {
            var list = _mails.Values
                .Where(m => m.ToPid == pid && m.Status != 2)
                .OrderByDescending(m => m.Id)
                .Take(50)
                .Select(m => new MailInfo
                {
                    MailId = m.Id,
                    FromPid = m.FromPid,
                    Title = m.Title,
                    Content = m.Content,
                    Coin = m.Coin,
                    ItemTid = m.ItemTid,
                    ItemNum = m.ItemNum,
                    Status = m.Status,
                    CreatedAt = m.CreatedAt,
                })
                .ToArray();

            return new ResMail { Code = 0, Mails = list };
        }
    }

    private IMessage MailSend(long pid, ReqMailSend req)
    {
        if (req.ToPid <= 0) return new ResMail { Code = ErrorCode.InvalidParam };

        lock (_lock)
        {
            long id = SendMailInternal(req.ToPid, pid,
                string.IsNullOrWhiteSpace(req.Title) ? "无标题" : req.Title,
                req.Content ?? "", req.Coin, 0, 0, 0);

            return new ResMail { Code = 0, MailId = id };
        }
    }

    private IMessage MailClaim(long pid, ReqMailClaim req)
    {
        lock (_lock)
        {
            if (!_mails.TryGetValue(req.MailId, out var m)) return new ResMail { Code = ErrorCode.NotFound };
            if (m.ToPid != pid) return new ResMail { Code = ErrorCode.NoPermission };
            if (m.Status == 2) return new ResMail { Code = ErrorCode.MailAlreadyClaimed };

            m.Status = 2;
            SaveMail(m);

            // 发放附件：Trade 只负责"发起发放"，真正加资产在 Base
            if (m.Coin > 0)
                CallBase(RpcMethod.AddCoin, new RpcAddCoinReq { Delta = m.Coin, Reason = "mail_claim" }, m.ToPid);

            if (m.ItemTid > 0 && m.ItemNum > 0)
                CallBase(RpcMethod.AddItem,
                    new RpcAddItemReq { Tid = m.ItemTid, Num = m.ItemNum, Reason = "mail_claim" }, m.ToPid);

            return new ResMail
            {
                Code = 0,
                MailId = m.Id,
                Coin = m.Coin,
                ItemTid = m.ItemTid,
                ItemNum = m.ItemNum,
            };
        }
    }

    /// <summary>内部发信（拍卖成交、系统补偿都走它）。</summary>
    public long SendMailInternal(long toPid, long fromPid, string title, string content,
                                 long coin, int itemTid, int itemNum, long instanceId)
    {
        var m = new Mail
        {
            Id = _nextMailId++,
            ToPid = toPid,
            FromPid = fromPid,
            Title = title,
            Content = content,
            Coin = coin,
            ItemTid = itemTid,
            ItemNum = itemNum,
            InstanceId = instanceId,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ExpireAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30L * 24 * 3600,
        };

        _mails[m.Id] = m;
        SaveMail(m);
        return m.Id;
    }

    // =================================================================
    //  聊天
    // =================================================================

    private const int MaxChatHistory = 200;

    private IMessage ChatSend(long pid, ReqChatSend req)
    {
        if (string.IsNullOrWhiteSpace(req.Content)) return new ResChat { Code = ErrorCode.InvalidParam };
        if (req.Content.Length > 200) req.Content = req.Content.Substring(0, 200);

        var line = new ChatLineRec
        {
            FromPid = pid,
            FromName = $"玩家{pid}",
            Channel = req.Channel,
            Content = req.Content,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };

        lock (_lock)
        {
            if (req.Channel == 0)
            {
                _world.Add(line);
                if (_world.Count > MaxChatHistory) _world.RemoveAt(0);
            }
            else
            {
                if (!_chats.TryGetValue(pid, out var list)) { list = new List<ChatLineRec>(); _chats[pid] = list; }
                list.Add(line);
                if (list.Count > MaxChatHistory) list.RemoveAt(0);
            }
        }

        return new ResChat { Code = 0 };
    }

    private IMessage ChatHistory(long pid, ReqChatHistory req)
    {
        int count = req.Count <= 0 ? 20 : Math.Min(req.Count, 100);

        lock (_lock)
        {
            var src = req.Channel == 0
                ? _world
                : (_chats.TryGetValue(pid, out var l) ? l : new List<ChatLineRec>());

            var lines = src.Skip(Math.Max(0, src.Count - count))
                .Select(x => new ChatLine
                {
                    FromPid = x.FromPid,
                    FromName = x.FromName,
                    Channel = x.Channel,
                    Content = x.Content,
                    CreatedAt = x.CreatedAt,
                })
                .ToArray();

            return new ResChat { Code = 0, Lines = lines };
        }
    }

    // =================================================================
    //  持久化（写穿：变更即写；规模大了再改批量）
    // =================================================================

    private void LoadFromDb()
    {
        try
        {
            using var conn = new MySqlConnection(_cs);
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id,name,level,leaderPid FROM guild";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var g = new Guild { Id = r.GetInt64(0), Name = r.GetString(1), Level = r.GetInt32(2), LeaderPid = r.GetInt64(3) };
                    _guilds[g.Id] = g;
                    _nextGuildId = Math.Max(_nextGuildId, g.Id + 1);
                }
            }

            foreach (var g in _guilds.Values)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT pid,name,position,contribution FROM guild_member WHERE gid=@g";
                cmd.Parameters.AddWithValue("@g", g.Id);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    g.Members.Add(new GuildMember
                    {
                        PlayerId = r.GetInt64(0),
                        Name = r.GetString(1),
                        Position = r.GetByte(2),
                        Contribution = r.GetInt64(3),
                    });
                    _playerGuild[r.GetInt64(0)] = g.Id;
                }
            }

            Log.Info($"[global] 载入 {_guilds.Count} 个公会");
        }
        catch (Exception ex)
        {
            Log.Warn($"[global] 载入公会失败（可能是首次启动）：{ex.Message}");
        }
    }

    private void SaveGuild(Guild g)
    {
        try
        {
            using var conn = new MySqlConnection(_cs);
            conn.Open();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO guild (id,name,level,leaderPid,createdAt) VALUES (@id,@n,@l,@lp,@t)
ON DUPLICATE KEY UPDATE name=VALUES(name), level=VALUES(level), leaderPid=VALUES(leaderPid)";
                cmd.Parameters.AddWithValue("@id", g.Id);
                cmd.Parameters.AddWithValue("@n", g.Name);
                cmd.Parameters.AddWithValue("@l", g.Level);
                cmd.Parameters.AddWithValue("@lp", g.LeaderPid);
                cmd.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                cmd.ExecuteNonQuery();
            }

            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM guild_member WHERE gid=@g";
                del.Parameters.AddWithValue("@g", g.Id);
                del.ExecuteNonQuery();
            }

            foreach (var m in g.Members)
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO guild_member (gid,pid,name,position,contribution) VALUES (@g,@p,@n,@s,@c)";
                ins.Parameters.AddWithValue("@g", g.Id);
                ins.Parameters.AddWithValue("@p", m.PlayerId);
                ins.Parameters.AddWithValue("@n", m.Name);
                ins.Parameters.AddWithValue("@s", m.Position);
                ins.Parameters.AddWithValue("@c", m.Contribution);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }
        catch (Exception ex) { Log.Warn($"[global] SaveGuild 失败：{ex.Message}"); }
    }

    private void DeleteGuild(long gid)
    {
        try
        {
            using var conn = new MySqlConnection(_cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM guild WHERE id=@g";
            cmd.Parameters.AddWithValue("@g", gid);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    private void SaveAuction(Auction a)
    {
        try
        {
            using var conn = new MySqlConnection(_cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO auction (id,sellerPid,instanceId,tid,num,price,itemBucket,status,expireAt,createdAt)
VALUES (@id,@s,@i,@t,@n,@p,@b,@st,@e,@c)
ON DUPLICATE KEY UPDATE status=VALUES(status), price=VALUES(price)";
            cmd.Parameters.AddWithValue("@id", a.Id);
            cmd.Parameters.AddWithValue("@s", a.SellerPid);
            cmd.Parameters.AddWithValue("@i", a.InstanceId);
            cmd.Parameters.AddWithValue("@t", a.Tid);
            cmd.Parameters.AddWithValue("@n", a.Num);
            cmd.Parameters.AddWithValue("@p", a.Price);
            cmd.Parameters.AddWithValue("@b", (byte)(a.Tid % 16));
            cmd.Parameters.AddWithValue("@st", a.Status);
            cmd.Parameters.AddWithValue("@e", a.ExpireAt);
            cmd.Parameters.AddWithValue("@c", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[global] SaveAuction 失败：{ex.Message}"); }
    }

    private void SaveMail(Mail m)
    {
        try
        {
            using var conn = new MySqlConnection(_cs);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO mail (id,toPid,fromPid,title,content,status,expireAt,createdAt)
VALUES (@id,@to,@from,@t,@c,@s,@e,@ca)
ON DUPLICATE KEY UPDATE status=VALUES(status)";
            cmd.Parameters.AddWithValue("@id", m.Id);
            cmd.Parameters.AddWithValue("@to", m.ToPid);
            cmd.Parameters.AddWithValue("@from", m.FromPid);
            cmd.Parameters.AddWithValue("@t", m.Title);
            cmd.Parameters.AddWithValue("@c", m.Content);
            cmd.Parameters.AddWithValue("@s", m.Status);
            cmd.Parameters.AddWithValue("@e", m.ExpireAt);
            cmd.Parameters.AddWithValue("@ca", m.CreatedAt);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Warn($"[global] SaveMail 失败：{ex.Message}"); }
    }

    public void Dispose()
    {
        _center?.Dispose();
        _trade?.Dispose();
        _chat?.Dispose();
    }
}
