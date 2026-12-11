using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

/// <summary>
/// Chat 服务：**频道 + 路由 + 投递**。
///
/// <para>
/// 线程模型：**单线程 actor**（<c>chat-state</c>）持有全部状态——
/// 在线路由表、公会成员表、各频道环形历史、消息序号、去重窗口。
/// 状态只在 actor 上读写，所以不需要锁，"世界频道顺序"天然确定。
/// </para>
///
/// <para>
/// <b>铁律：actor 里不做 I/O。</b>投递（发网关 RPC）、向 Base 刷新资料，全部在
/// handler / <see cref="ChatEgress"/> 线程上做；actor 只产出"投递计划"。
/// </para>
///
/// <para>
/// 投递拓扑（10 万在线时方案 A 需要 ~18 核，方案 B 只要 ~2 核）：
/// <list type="bullet">
/// <item>世界 / 场景：Chat 只产出 **1 条频道事件**，每台网关各 1 份 → 网关本地 fan-out；</item>
/// <item>公会 / 私聊：Chat 按 **目标 pid 定向**，交给网关已有的 <c>GatewayPush</c> 批次链路。</item>
/// </list>
/// </para>
/// </summary>
public sealed class ChatService : IDisposable
{
    private readonly ChatConfig _cfg;
    private readonly SingleThreadActor _state = new("chat-state");
    private readonly ChatEgress _egress;
    private readonly RpcServer _rpc;

    // ---------------------------------------------------------------- actor 状态

    private readonly Dictionary<long, ChatRouteEntry> _routes = new();
    private readonly Dictionary<string, GatewayRef> _gateways = new();

    /// <summary>世界频道历史。</summary>
    private readonly MessageRing _world;

    /// <summary>场景频道历史：SceneKey → 环形。</summary>
    private readonly Dictionary<long, ScopeRing> _sceneRings = new();

    /// <summary>公会频道历史：GuildId → 环形。</summary>
    private readonly Dictionary<long, ScopeRing> _guildRings = new();

    /// <summary>私聊历史：会话对（小 pid, 大 pid）→ 环形。</summary>
    private readonly Dictionary<(long, long), ScopeRing> _privateRings = new();

    /// <summary>公会成员关系（由 Center 全量同步）：pid → gid。</summary>
    private readonly Dictionary<long, long> _pidGuild = new();

    /// <summary>gid → 成员 pid 列表。</summary>
    private readonly Dictionary<long, List<long>> _guildMembers = new();

    /// <summary>本轮公会同步的分片暂存（收到最后一个分片才整表替换）。</summary>
    private Dictionary<long, List<long>> _guildStaging = new();
    private long _guildStagingVersion = -1;
    private int _guildStagingChunks;

    private readonly Dictionary<long, DedupeWindow> _dedupe = new();

    // ---------------------------------------------------------------- P1 治理状态

    /// <summary>系统公告历史（频道 4）。</summary>
    private readonly MessageRing _system;

    private readonly SensitiveWordFilter _filter;

    /// <summary>世界频道全服速率上限。</summary>
    private readonly RateBucket _worldRate;

    /// <summary>每玩家令牌桶（发言限流）。</summary>
    private readonly Dictionary<long, RateBucket> _rate = new();

    /// <summary>禁言：pid → 到期时间（Unix 毫秒，0 表示没有）。</summary>
    private readonly Dictionary<long, long> _muteUntil = new();

    /// <summary>黑名单：pid → 被自己拉黑的人。</summary>
    private readonly Dictionary<long, HashSet<long>> _blocks = new();

    private long _nextMsgId;

    // ---------------------------------------------------------------- 可见统计（volatile）

    private volatile int _routeCount;
    private volatile int _gatewayCount;
    private volatile int _guildMemberCount;
    private long _guildVersion;
    private long _msgsWorld;
    private long _msgsScene;
    private long _msgsGuild;
    private long _msgsPrivate;
    private long _rejected;
    private long _dedupeHits;
    private long _profileRefreshes;
    private long _msgsSystem;
    private long _throttled;
    private long _mutedRejects;
    private long _filtered;
    private long _blockedRejects;
    private long _announcements;
    private long _rawPushed;
    private long _rawPushMissed;

    private volatile int _mutedCount;

    private readonly Timer _sweepTimer;
    private readonly Timer _statsTimer;

    private long _lastGuildSyncMs;
    private long _lastGuildAskMs;

    private const int GuildSyncAskIntervalMs = 300_000;
    private const int GuildChunkSize = 2000;

    public ChatService(int port, ChatConfig cfg = null)
    {
        _cfg = cfg ?? new ChatConfig();

        // 序号从"毫秒时间戳 × 1000"起：进程重启后不会回退到旧 id（客户端按 id 排序/分页）。
        _nextMsgId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

        _world = new MessageRing(_cfg.MaxHistoryPerChannel);
        _system = new MessageRing(_cfg.MaxHistoryPerChannel);
        _filter = _cfg.CreateFilter();
        _worldRate = new RateBucket(_cfg.WorldMsgsPerSec, _cfg.WorldMsgsPerSec);
        _egress = new ChatEgress(_cfg.EgressQueue);

        _rpc = new RpcServer("chat", port);
        Register();

        _sweepTimer = new Timer(_ => Sweep(), null, 30_000, 30_000);
        _statsTimer = new Timer(_ => LogStats(), null, 10_000, 10_000);

        if (!_filter.IsEmpty)
            Log.Info($"[chat] 敏感词表已加载（{_cfg.BannedWords.Length} 个词，命中替换为 *）");
    }

    public void Start()
    {
        _rpc.Start();

        // 拉公会成员全量：Chat 需要 gid→members 才能做公会频道的定向投递。
        // Center 不在线时这里静默失败，Sweep 会每 5 分钟重试一次（自愈）。
        AskGuildSync();
    }

    public void Dispose()
    {
        try { _sweepTimer.Dispose(); } catch { }
        try { _statsTimer.Dispose(); } catch { }
        try { _rpc.Dispose(); } catch { }
        try { _egress.Dispose(); } catch { }
        try { _state.Dispose(); } catch { }
    }

    public string Stats =>
        $"online={_routeCount} gateways={_gatewayCount} guildMembers={_guildMemberCount} guildVer={Interlocked.Read(ref _guildVersion)} " +
        $"world={Interlocked.Read(ref _msgsWorld)} scene={Interlocked.Read(ref _msgsScene)} " +
        $"guild={Interlocked.Read(ref _msgsGuild)} private={Interlocked.Read(ref _msgsPrivate)} " +
        $"system={Interlocked.Read(ref _msgsSystem)} rawPush={Interlocked.Read(ref _rawPushed)} rawMiss={Interlocked.Read(ref _rawPushMissed)} " +
        $"reject={Interlocked.Read(ref _rejected)} dedupe={Interlocked.Read(ref _dedupeHits)} " +
        $"throttle={Interlocked.Read(ref _throttled)} mutedReject={Interlocked.Read(ref _mutedRejects)} " +
        $"mutedNow={_mutedCount} filtered={Interlocked.Read(ref _filtered)} " +
        $"blockReject={Interlocked.Read(ref _blockedRejects)} announce={Interlocked.Read(ref _announcements)} " +
        $"profileRefresh={Interlocked.Read(ref _profileRefreshes)} " +
        $"actorQ={_state.Depth} egress[{_egress.Stats}]";

    // =================================================================
    //  RPC 注册
    // =================================================================

    private void Register()
    {
        _rpc.Register(RpcMethod.ChatSend, env => GlobalRpc.HandleAsync<ReqChatSend>(env, ChatSendAsync));
        _rpc.Register(RpcMethod.ChatHistory, env => GlobalRpc.HandleAsync<ReqChatHistory>(env, ChatHistoryAsync));

        // 路由登记/续约/离开都是单向调用，处理完直接返回，不回包。
        _rpc.Register(RpcMethod.ChatRoute, HandleRoute);
        _rpc.Register(RpcMethod.ChatLeave, HandleLeave);

        // Center → Chat：公会成员全量分片。
        _rpc.Register(RpcMethod.ChatGuildSync, HandleGuildSync);

        // 推送总线：任意服务 → Chat → 网关 → 指定玩家
        _rpc.Register(RpcMethod.ChatPush, HandleRawPush);

        // P1 治理
        _rpc.Register(RpcMethod.ChatBlock, env => GlobalRpc.HandleAsync<ReqChatBlock>(env, ChatBlockAsync));
        _rpc.Register(RpcMethod.ChatBlockList, env => GlobalRpc.HandleAsync<ReqChatBlockList>(env, ChatBlockListAsync));
        _rpc.Register(RpcMethod.ChatMute, HandleMute);
        _rpc.Register(RpcMethod.ChatAnnounce, HandleAnnounce);
    }

    // =================================================================
    //  P1 治理：黑名单 / 禁言 / 系统公告
    // =================================================================

    private Task<IMessage> ChatBlockAsync(long pid, ReqChatBlock req)
        => _state.RunAsync<IMessage>(() => ApplyBlock(pid, req));

    /// <summary>只在 actor 线程执行：拉黑/解除，限制每人最多拉黑 N 个。</summary>
    private IMessage ApplyBlock(long pid, ReqChatBlock req)
    {
        if (pid <= 0) return new ResChatBlock { Code = ErrorCode.NotAuthed };
        if (req.TargetPid <= 0 || req.TargetPid == pid)
            return new ResChatBlock { Code = ErrorCode.InvalidParam, TargetPid = req.TargetPid, Message = "目标无效" };

        if (req.Block)
        {
            if (!_blocks.TryGetValue(pid, out var set))
            {
                set = new HashSet<long>();
                _blocks[pid] = set;
            }

            if (set.Count >= _cfg.MaxBlockPerPlayer && !set.Contains(req.TargetPid))
                return new ResChatBlock { Code = ErrorCode.InvalidParam, TargetPid = req.TargetPid, Message = "黑名单已满" };

            set.Add(req.TargetPid);
        }
        else if (_blocks.TryGetValue(pid, out var cur))
        {
            cur.Remove(req.TargetPid);
            if (cur.Count == 0) _blocks.Remove(pid);
        }

        return new ResChatBlock { Code = 0, TargetPid = req.TargetPid, Blocked = req.Block };
    }

    private Task<IMessage> ChatBlockListAsync(long pid, ReqChatBlockList _)
        => _state.RunAsync<IMessage>(() =>
        {
            if (!_blocks.TryGetValue(pid, out var set) || set.Count == 0)
                return new ResChatBlockList { Code = 0, TargetPids = Array.Empty<long>() };

            var arr = new long[set.Count];
            set.CopyTo(arr);
            return new ResChatBlockList { Code = 0, TargetPids = arr };
        });

    /// <summary>管理接口：禁言/解禁。`Seconds &lt;= 0` 表示解除。</summary>
    private RpcEnvelope HandleMute(RpcEnvelope env)
    {
        var req = RpcCodec.Deserialize<RpcChatMute>(env.Payload);
        if (req == null || req.PlayerId <= 0)
            return new RpcEnvelope { Code = 0, Payload = RpcCodec.Serialize(new RpcChatMuteResp { Code = ErrorCode.InvalidParam }) };

        int seconds = req.Seconds <= 0 ? 0 : Math.Min(req.Seconds, _cfg.MaxMuteSeconds);
        long until = seconds <= 0 ? 0 : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + seconds * 1000L;

        _state.Post(() =>
        {
            if (until <= 0) _muteUntil.Remove(req.PlayerId);
            else _muteUntil[req.PlayerId] = until;
            _mutedCount = _muteUntil.Count;
        });

        Log.Info($"[chat] 禁言 player={req.PlayerId} seconds={seconds} reason={req.Reason}");

        return new RpcEnvelope
        {
            Code = 0,
            Payload = RpcCodec.Serialize(new RpcChatMuteResp
            {
                Code = 0,
                PlayerId = req.PlayerId,
                UntilUnixMs = until,
            }),
        };
    }

    /// <summary>管理接口：发系统公告（频道 4，发送者固定为"系统"）。</summary>
    private RpcEnvelope HandleAnnounce(RpcEnvelope env)
    {
        var req = RpcCodec.Deserialize<RpcChatAnnounce>(env.Payload);
        string text = req?.Content?.Trim();

        if (string.IsNullOrEmpty(text))
            return new RpcEnvelope { Code = 0, Payload = RpcCodec.Serialize(new RpcAck { Code = ErrorCode.InvalidParam }) };

        if (!_filter.IsEmpty) text = _filter.Apply(text);
        if (text.Length > _cfg.MaxContentLength) text = text.Substring(0, _cfg.MaxContentLength);

        _state.Post(() => AppendAnnounce(text));
        return new RpcEnvelope { Code = 0, Payload = RpcCodec.Serialize(new RpcAck()) };
    }

    /// <summary>只在 actor 线程执行：写系统历史 + 广播给所有网关。</summary>
    private void AppendAnnounce(string text)
    {
        var msg = new ChatMsgBody
        {
            ServerMsgId = _nextMsgId++,
            Channel = ChatChannel.System,
            From = new PlayerBrief { PlayerId = 0, Name = _cfg.SystemSenderName },
            Content = text,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };

        _system.Add(msg);
        _msgsSystem++;
        _announcements++;

        _egress.Post(new ChatDelivery { Msg = msg, Broadcast = SnapshotGateways() });
    }

    private RpcEnvelope HandleRoute(RpcEnvelope env)
    {
        var req = RpcCodec.Deserialize<RpcChatRouteBatch>(env.Payload);
        var entries = req?.Entries;
        if (entries == null || entries.Length == 0) return new RpcEnvelope { Code = 0 };

        // Post（不等待）：路由登记是"写操作 + 无返回"，用 RunAsync 会让网关多等一次调度。
        // actor 队列是 FIFO，所以"先 route 再 send"的顺序仍然成立。
        _state.Post(() =>
        {
            for (int i = 0; i < entries.Length; i++) ApplyRoute(entries[i]);
        });

        return new RpcEnvelope { Code = 0 };
    }

    private RpcEnvelope HandleLeave(RpcEnvelope env)
    {
        var req = RpcCodec.Deserialize<RpcChatLeave>(env.Payload);
        if (req.PlayerId > 0) _state.Post(() => ApplyLeave(req.PlayerId, req.Host, req.Port));        return new RpcEnvelope { Code = 0 };
    }

    private RpcEnvelope HandleGuildSync(RpcEnvelope env)
    {
        var req = RpcCodec.Deserialize<RpcGuildSyncChunk>(env.Payload);
        // 注意：空数组经 protobuf 序列化会变成 null。全服没有公会时 Center 推的就是
        // "1 片、0 条"，这里不能因为 Pairs==null 就丢掉——否则 Chat 永远等不到最后一片。
        if (req != null && req.ChunkCount > 0) _state.Post(() => ApplyGuildChunk(req));
        return new RpcEnvelope { Code = 0 };
    }

    // =================================================================
    //  在线路由（actor 内）
    // =================================================================

    private void ApplyRoute(RpcChatRoute r)
    {
        if (r == null || r.PlayerId <= 0 || string.IsNullOrEmpty(r.Host) || r.Port <= 0) return;

        long now = Environment.TickCount64;

        if (!_routes.TryGetValue(r.PlayerId, out var e))
        {
            e = new ChatRouteEntry { PlayerId = r.PlayerId };
            _routes[r.PlayerId] = e;
            _routeCount = _routes.Count;
        }

        if (e.Host != r.Host || e.Port != r.Port)
        {
            if (e.Host.Length > 0) ReleaseGateway(e.Host, e.Port);
            e.Host = r.Host;
            e.Port = r.Port;
            AddGateway(e.Host, e.Port);
        }

        e.SceneKey = r.SceneKey;
        e.Name = r.Name ?? "";
        e.Level = r.Level;
        e.LastSeenMs = now;
        e.ProfileAtMs = now;      // 网关上报的就是它刚查出来的值
    }

    private void ApplyLeave(long pid, string host = null, int port = 0)
    {
        if (!_routes.TryGetValue(pid, out var e)) return;

        // 顶号场景：旧网关的 Leave 可能晚于新网关的 Route 到达。
        // 只删"来自同一台网关"的路由，否则会把刚登记的新路由删掉。
        if (!string.IsNullOrEmpty(host) && port > 0 && (e.Host != host || e.Port != port)) return;

        _routes.Remove(pid);
        _routeCount = _routes.Count;
        if (e.Host.Length > 0) ReleaseGateway(e.Host, e.Port);
        _dedupe.Remove(pid);
        _rate.Remove(pid);
    }

    private void AddGateway(string host, int port)
    {
        string key = host + ":" + port;
        if (!_gateways.TryGetValue(key, out var g))
        {
            g = new GatewayRef { Host = host, Port = port };
            _gateways[key] = g;
        }
        g.Count++;
        _gatewayCount = _gateways.Count;
    }

    private void ReleaseGateway(string host, int port)
    {
        string key = host + ":" + port;
        if (!_gateways.TryGetValue(key, out var g)) return;

        g.Count--;
        if (g.Count <= 0) _gateways.Remove(key);
        _gatewayCount = _gateways.Count;
    }

    private ChatEndpoint[] SnapshotGateways()
    {
        var list = new ChatEndpoint[_gateways.Count];
        int i = 0;
        foreach (var g in _gateways.Values) list[i++] = new ChatEndpoint(g.Host, g.Port);
        return list;
    }

    private bool TryEndpoint(string host, int port, out ChatEndpoint ep)
    {
        ep = new ChatEndpoint(host, port);
        return !string.IsNullOrEmpty(host) && port > 0;
    }

    // =================================================================
    //  发送
    // =================================================================

    private async Task<IMessage> ChatSendAsync(long pid, ReqChatSend req)
    {
        if (pid <= 0) return Ack(ErrorCode.NotAuthed, req.ClientMsgId, 0, "未鉴权");
        if (req == null) return Ack(ErrorCode.InvalidParam, 0, 0, "空请求");

        if (string.IsNullOrWhiteSpace(req.Content))
            return Ack(ErrorCode.InvalidParam, req.ClientMsgId, 0, "内容为空");

        string content = req.Content.Trim();

        // 敏感词替换在 actor 外做（纯 CPU），actor 里只处理状态。
        if (!_filter.IsEmpty)
        {
            string filtered = _filter.Apply(content);
            if (!ReferenceEquals(filtered, content) && filtered != content)
            {
                Interlocked.Increment(ref _filtered);
                content = filtered;
            }
        }

        if (content.Length > _cfg.MaxContentLength) content = content.Substring(0, _cfg.MaxContentLength);

        if (req.Channel > ChatChannel.System)
            return Ack(ErrorCode.InvalidParam, req.ClientMsgId, 0, "未知频道");

        // 系统公告只能由服务端发
        if (req.Channel == ChatChannel.System)
            return Ack(ErrorCode.NoPermission, req.ClientMsgId, 0, "系统频道不可发言");

        var plan = await _state.RunAsync(() => PlanSend(pid, req.Channel, req.TargetPid, content, req.ClientMsgId, req.MentionPids))
                               .ConfigureAwait(false);

        if (plan.Delivery != null) _egress.Post(plan.Delivery);

        // 名字/等级过期：异步刷新，**本次消息仍用旧值**（聊天不能等 Base）。
        if (plan.RefreshPid > 0) _ = RefreshProfileAsync(plan.RefreshPid);

        return plan.Resp;
    }

    private struct SendPlan
    {
        public IMessage Resp;
        public ChatDelivery Delivery;
        public long RefreshPid;
    }

    /// <summary>只在 actor 线程执行：校验 → 写历史 → 生成投递计划。</summary>
    private SendPlan PlanSend(long pid, byte channel, long targetPid, string content, long clientMsgId, long[] mentionPids)
    {
        if (!_routes.TryGetValue(pid, out var me))
        {
            Interlocked.Increment(ref _rejected);
            return new SendPlan { Resp = Ack(ErrorCode.InvalidState, clientMsgId, 0, "不在线") };
        }

        // ---- P1：禁言 ----
        long nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_muteUntil.TryGetValue(pid, out long until))
        {
            if (until > nowUnixMs)
            {
                Interlocked.Increment(ref _mutedRejects);
                long left = Math.Max(1, (until - nowUnixMs) / 1000);
                return new SendPlan { Resp = Ack(ErrorCode.ChatMuted, clientMsgId, 0, $"禁言中，剩余 {left} 秒") };
            }

            _muteUntil.Remove(pid);
            _mutedCount = _muteUntil.Count;
        }

        // 客户端重发（网络抖动）→ 直接回上次的序号，不重复写历史/投递。
        var window = GetDedupe(pid);
        if (clientMsgId != 0 && window.TryGet(clientMsgId, out long existed))
        {
            Interlocked.Increment(ref _dedupeHits);
            return new SendPlan { Resp = Ack(ErrorCode.Ok, clientMsgId, existed, "") };
        }

        long gid = 0;
        long sceneKey = 0;
        ChatMsgBody msg;

        switch (channel)
        {
            case ChatChannel.World:
                break;

            case ChatChannel.Scene:
                if (me.SceneKey == 0)
                {
                    Interlocked.Increment(ref _rejected);
                    return new SendPlan { Resp = Ack(ErrorCode.ChatNotInScene, clientMsgId, 0, "不在场景") };
                }
                sceneKey = me.SceneKey;
                break;

            case ChatChannel.Guild:
                if (!_pidGuild.TryGetValue(pid, out gid) || gid == 0)
                {
                    Interlocked.Increment(ref _rejected);
                    return new SendPlan { Resp = Ack(ErrorCode.ChatNoGuild, clientMsgId, 0, "没有公会") };
                }
                break;

            case ChatChannel.Private:
                if (targetPid <= 0 || targetPid == pid)
                {
                    Interlocked.Increment(ref _rejected);
                    return new SendPlan { Resp = Ack(ErrorCode.InvalidParam, clientMsgId, 0, "目标无效") };
                }
                if (!_routes.ContainsKey(targetPid))
                {
                    Interlocked.Increment(ref _rejected);
                    return new SendPlan { Resp = Ack(ErrorCode.ChatTargetOffline, clientMsgId, 0, "对方不在线") };
                }

                // 对方把我拉黑了：私聊直接拒（频道消息不做服务端逐人过滤，成本是 O(消息×观察者)）
                if (_blocks.TryGetValue(targetPid, out var blocked) && blocked.Contains(pid))
                {
                    Interlocked.Increment(ref _blockedRejects);
                    return new SendPlan { Resp = Ack(ErrorCode.ChatBlocked, clientMsgId, 0, "对方设置了消息屏蔽") };
                }
                break;
        }

        // ---- P1：令牌桶限流（每玩家）----
        var bucket = GetRate(pid);
        if (!bucket.TryTake())
        {
            Interlocked.Increment(ref _throttled);
            return new SendPlan { Resp = Ack(ErrorCode.ChatTooFast, clientMsgId, 0, "发言太快，请稍后") };
        }

        // ---- P1：世界频道全服上限 ----
        if (channel == ChatChannel.World && !_worldRate.TryTake())
        {
            Interlocked.Increment(ref _throttled);
            return new SendPlan { Resp = Ack(ErrorCode.ChatTooFast, clientMsgId, 0, "世界频道太火爆，请稍后") };
        }

        long nowMs = Environment.TickCount64;

        msg = new ChatMsgBody
        {
            ServerMsgId = _nextMsgId++,
            Channel = channel,
            From = new PlayerBrief
            {
                PlayerId = pid,
                Name = me.Name,
                Level = me.Level,
            },
            Content = content,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            SceneKey = sceneKey,
            GuildId = gid,
            TargetPid = channel == ChatChannel.Private ? targetPid : 0,
            MentionPids = FilterMentions(pid, targetPid, channel, mentionPids),
        };

        // ---- 写历史 ----
        switch (channel)
        {
            case ChatChannel.World:
                _world.Add(msg);
                _msgsWorld++;
                break;
            case ChatChannel.Scene:
                GetSceneRing(sceneKey, nowMs).Add(msg);
                _msgsScene++;
                break;
            case ChatChannel.Guild:
                GetGuildRing(gid, nowMs).Add(msg);
                _msgsGuild++;
                break;
            case ChatChannel.Private:
                GetPrivateRing(pid, targetPid, nowMs).Add(msg);
                _msgsPrivate++;
                break;
        }

        window.Add(clientMsgId, msg.ServerMsgId);

        // ---- 生成投递计划 ----
        var delivery = new ChatDelivery { Msg = msg };

        if (channel == ChatChannel.World || channel == ChatChannel.Scene)
        {
            delivery.Broadcast = SnapshotGateways();
        }
        else if (channel == ChatChannel.Guild)
        {
            delivery.Targets = BuildGuildTargets(gid, pid);
        }
        else
        {
            delivery.Targets = BuildPrivateTargets(pid, targetPid);
        }

        // 资料过期就带出去，让 handler 异步刷新
        long refreshPid = 0;
        if (!me.RefreshPending && nowMs - me.ProfileAtMs > _cfg.ProfileRefreshMs)
        {
            me.RefreshPending = true;
            refreshPid = pid;
        }

        return new SendPlan
        {
            Resp = Ack(ErrorCode.Ok, clientMsgId, msg.ServerMsgId, ""),
            Delivery = delivery,
            RefreshPid = refreshPid,
        };
    }

    /// <summary>公会频道：成员里**在线**的那些，按网关分组。</summary>
    private List<(ChatEndpoint, List<long>)> BuildGuildTargets(long gid, long self)
    {
        if (!_guildMembers.TryGetValue(gid, out var members) || members.Count == 0) return null;

        var buckets = new Dictionary<string, (ChatEndpoint ep, List<long> pids)>();

        for (int i = 0; i < members.Count; i++)
        {
            long mpid = members[i];
            if (!_routes.TryGetValue(mpid, out var r)) continue;      // 离线：不投递
            if (!TryEndpoint(r.Host, r.Port, out var ep)) continue;

            string key = ep.Key;
            if (!buckets.TryGetValue(key, out var b))
            {
                b = (ep, new List<long>());
                buckets[key] = b;
            }
            b.pids.Add(mpid);
        }

        if (buckets.Count == 0) return null;

        var list = new List<(ChatEndpoint, List<long>)>(buckets.Count);
        foreach (var b in buckets.Values) list.Add((b.ep, b.pids));
        return list;
    }

    /// <summary>私聊：目标 + 自己（自己的其它端也要看到这条）。</summary>
    private List<(ChatEndpoint, List<long>)> BuildPrivateTargets(long self, long target)
    {
        var buckets = new Dictionary<string, (ChatEndpoint ep, List<long> pids)>();

        AddTarget(buckets, target);
        AddTarget(buckets, self);

        if (buckets.Count == 0) return null;

        var list = new List<(ChatEndpoint, List<long>)>(buckets.Count);
        foreach (var b in buckets.Values) list.Add((b.ep, b.pids));
        return list;
    }

    private void AddTarget(Dictionary<string, (ChatEndpoint ep, List<long> pids)> buckets, long pid)
    {
        if (!_routes.TryGetValue(pid, out var r)) return;
        if (!TryEndpoint(r.Host, r.Port, out var ep)) return;

        string key = ep.Key;
        if (!buckets.TryGetValue(key, out var b))
        {
            b = (ep, new List<long>());
            buckets[key] = b;
        }
        b.pids.Add(pid);
    }

    private DedupeWindow GetDedupe(long pid)
    {
        if (!_dedupe.TryGetValue(pid, out var w))
        {
            w = new DedupeWindow(_cfg.ClientMsgWindow);
            _dedupe[pid] = w;
        }
        return w;
    }

    private RateBucket GetRate(long pid)
    {
        if (!_rate.TryGetValue(pid, out var b))
        {
            b = new RateBucket(_cfg.PlayerMsgBurst, _cfg.PlayerMsgsPerSec);
            _rate[pid] = b;
        }
        return b;
    }

    /// <summary>
    /// @提及：只保留**在线**的、非自己的、限量 N 个。
    /// <para>私聊里只保留目标本人（@ 别人的私聊消息对方看不到）。</para>
    /// </summary>
    private long[] FilterMentions(long pid, long targetPid, byte channel, long[] requested)
    {
        if (requested == null || requested.Length == 0) return null;

        List<long> kept = null;

        for (int i = 0; i < requested.Length; i++)
        {
            long mp = requested[i];
            if (mp <= 0 || mp == pid) continue;
            if (channel == ChatChannel.Private && mp != targetPid) continue;
            if (!_routes.ContainsKey(mp)) continue;

            kept ??= new List<long>(Math.Min(requested.Length, _cfg.MaxMention));
            if (kept.Count >= _cfg.MaxMention) break;
            if (!kept.Contains(mp)) kept.Add(mp);
        }

        return kept?.ToArray();
    }

    private static IMessage Ack(int code, long clientMsgId, long serverMsgId, string message)
        => new ResChatSend { Code = code, ClientMsgId = clientMsgId, ServerMsgId = serverMsgId, Message = message ?? "" };

    // =================================================================
    //  历史
    // =================================================================

    private Task<IMessage> ChatHistoryAsync(long pid, ReqChatHistory req)
        => _state.RunAsync<IMessage>(() => BuildHistory(pid, req));

    /// <summary>只在 actor 线程执行。</summary>
    private IMessage BuildHistory(long pid, ReqChatHistory req)
    {
        int count = req.Count <= 0 ? 20 : Math.Min(req.Count, 100);
        long nowMs = Environment.TickCount64;

        MessageRing ring = req.Channel switch
        {
            ChatChannel.World => _world,
            ChatChannel.Scene => PeekSceneRing(ResolveSceneScope(pid, req.ScopeId), nowMs),
            ChatChannel.Guild => PeekGuildRing(ResolveGuildScope(pid, req.ScopeId), nowMs),
            ChatChannel.Private => PeekPrivateRing(pid, req.ScopeId, nowMs),
            ChatChannel.System => _system,
            _ => null,
        };

        if (ring == null)
            return new ResChatHistory { Code = 0, Lines = Array.Empty<ChatMsgBody>(), NextBeforeMsgId = 0 };

        var lines = ring.Snapshot(count, req.BeforeMsgId);
        long next = ring.NextCursor(lines.Length, req.BeforeMsgId);

        return new ResChatHistory { Code = 0, Lines = lines, NextBeforeMsgId = next };
    }

    private long ResolveSceneScope(long pid, long scopeId)
    {
        if (scopeId != 0) return scopeId;
        return _routes.TryGetValue(pid, out var r) ? r.SceneKey : 0;
    }

    private long ResolveGuildScope(long pid, long scopeId)
    {
        if (scopeId != 0) return scopeId;
        return _pidGuild.TryGetValue(pid, out long gid) ? gid : 0;
    }

    private MessageRing PeekSceneRing(long sceneKey, long nowMs)
    {
        if (sceneKey == 0 || !_sceneRings.TryGetValue(sceneKey, out var s)) return null;
        s.LastUsedMs = nowMs;
        return s.Ring;
    }

    private MessageRing GetSceneRing(long sceneKey, long nowMs)
    {
        if (!_sceneRings.TryGetValue(sceneKey, out var s))
        {
            Evict(_sceneRings, _cfg.MaxSceneScopes, x => x.LastUsedMs);
            s = new ScopeRing(_cfg.MaxHistoryPerChannel, nowMs);
            _sceneRings[sceneKey] = s;
        }

        s.LastUsedMs = nowMs;
        return s.Ring;
    }

    private MessageRing PeekGuildRing(long gid, long nowMs)
    {
        if (gid == 0 || !_guildRings.TryGetValue(gid, out var s)) return null;
        s.LastUsedMs = nowMs;
        return s.Ring;
    }

    private MessageRing GetGuildRing(long gid, long nowMs)
    {
        if (!_guildRings.TryGetValue(gid, out var s))
        {
            Evict(_guildRings, _cfg.MaxGuildScopes, x => x.LastUsedMs);
            s = new ScopeRing(_cfg.MaxHistoryPerChannel, nowMs);
            _guildRings[gid] = s;
        }

        s.LastUsedMs = nowMs;
        return s.Ring;
    }

    private static (long, long) PairKey(long a, long b) => a < b ? (a, b) : (b, a);

    private MessageRing PeekPrivateRing(long self, long peer, long nowMs)
    {
        if (peer <= 0) return null;
        var key = PairKey(self, peer);
        if (!_privateRings.TryGetValue(key, out var s)) return null;
        s.LastUsedMs = nowMs;
        return s.Ring;
    }

    private MessageRing GetPrivateRing(long self, long peer, long nowMs)
    {
        var key = PairKey(self, peer);
        if (!_privateRings.TryGetValue(key, out var s))
        {
            Evict(_privateRings, _cfg.MaxPrivateScopes, x => x.LastUsedMs);
            s = new ScopeRing(_cfg.MaxHistoryPerChannel, nowMs);
            _privateRings[key] = s;
        }

        s.LastUsedMs = nowMs;
        return s.Ring;
    }

    /// <summary>scope 数量超上限时淘汰最久未使用的一个。</summary>
    private static void Evict<TKey, TVal>(Dictionary<TKey, TVal> map, int cap, Func<TVal, long> ageOf)
    {
        if (map.Count < cap) return;

        TKey victim = default!;
        long oldest = long.MaxValue;
        bool found = false;

        foreach (var kv in map)
        {
            long age = ageOf(kv.Value);
            if (age >= oldest) continue;
            oldest = age;
            victim = kv.Key;
            found = true;
        }

        if (found) map.Remove(victim);
    }

    // =================================================================
    //  公会成员同步（Center → Chat）
    // =================================================================

    /// <summary>推送总线：一条已编码的消息推给指定玩家（玩家不在线就丢弃计数）。</summary>
    private RpcEnvelope HandleRawPush(RpcEnvelope env)
    {
        var req = RpcCodec.Deserialize<RpcChatPush>(env.Payload);
        if (req == null || req.PlayerId <= 0 || req.MsgId == 0 || req.Body == null || req.Body.Length == 0)
            return new RpcEnvelope { Code = ErrorCode.InvalidParam };

        _state.Post(() => DispatchRawPush(req));
        return new RpcEnvelope { Code = 0 };
    }

    /// <summary>只在 actor 线程执行：查路由 → 生成一条定向投递计划。</summary>
    private void DispatchRawPush(RpcChatPush req)
    {
        if (!_routes.TryGetValue(req.PlayerId, out var r) || !TryEndpoint(r.Host, r.Port, out var ep))
        {
            Interlocked.Increment(ref _rawPushMissed);
            return;
        }

        Interlocked.Increment(ref _rawPushed);

        var plan = new ChatDelivery { RawMsgId = req.MsgId, RawBody = req.Body };
        plan.Targets = new List<(ChatEndpoint, List<long>)>(1)
        {
            (ep, new List<long> { req.PlayerId }),
        };

        _egress.Post(plan);
    }
    private void ApplyGuildChunk(RpcGuildSyncChunk chunk)
    {
        // 版本变了：丢弃上一轮没拼完的分片，重新开始。
        if (chunk.Version != _guildStagingVersion)
        {
            _guildStaging = new Dictionary<long, List<long>>();
            _guildStagingVersion = chunk.Version;
            _guildStagingChunks = 0;
        }

        var pairs = chunk.Pairs;
        for (int i = 0; i < (pairs?.Length ?? 0); i++)
        {
            var p = pairs[i];
            if (p == null || p.GuildId <= 0 || p.PlayerId <= 0) continue;

            if (!_guildStaging.TryGetValue(p.GuildId, out var list))
            {
                list = new List<long>();
                _guildStaging[p.GuildId] = list;
            }
            list.Add(p.PlayerId);
        }

        _guildStagingChunks++;

        // 最后一个分片到了才整表替换：避免"同步到一半"时公会频道丢人/多人。
        if (_guildStagingChunks < chunk.ChunkCount) return;

        _guildMembers.Clear();
        _pidGuild.Clear();

        int total = 0;
        foreach (var kv in _guildStaging)
        {
            _guildMembers[kv.Key] = kv.Value;
            total += kv.Value.Count;
            for (int i = 0; i < kv.Value.Count; i++) _pidGuild[kv.Value[i]] = kv.Key;
        }

        _guildStaging = new Dictionary<long, List<long>>();
        Interlocked.Exchange(ref _guildVersion, chunk.Version);
        _guildMemberCount = total;
        _lastGuildSyncMs = Environment.TickCount64;

        Log.Info($"[chat] 公会成员同步完成 ver={chunk.Version} guilds={_guildMembers.Count} members={total}");
    }

    /// <summary>让 Center 重推一次公会全量（启动时 / 长时间没同步时）。</summary>
    private void AskGuildSync()
    {
        long now = Environment.TickCount64;
        if (now - _lastGuildAskMs < 10_000) return;
        _lastGuildAskMs = now;

        _ = Task.Run(async () =>
        {
            try
            {
                var ok = await RpcClient.For("center")
                    .PostAsync(RpcMethod.GuildSyncAll, new RpcGuildSyncNow()).ConfigureAwait(false);
                if (!ok) Log.Warn("[chat] 请求公会同步失败（Center 未就绪？）");
            }
            catch (Exception ex)
            {
                Log.Warn($"[chat] 请求公会同步异常：{ex.Message}");
            }
        });
    }

    // =================================================================
    //  资料刷新（等级会变，名字/等级快照需要保鲜）
    // =================================================================

    /// <summary>向 Base 取一次玩家基础资料，回来后在 actor 上更新（不阻塞发送）。</summary>
    private async Task RefreshProfileAsync(long pid)
    {
        try
        {
            var resp = await RpcClient.For("base")
                .CallAsync(RpcMethod.PlayerProfile, new RpcProfileReq { TargetPid = pid }, 2000)
                .ConfigureAwait(false);

            if (resp.Code != 0) return;

            var profile = RpcCodec.Deserialize<RpcProfileResp>(resp.Payload);
            if (profile == null || profile.Code != 0) return;

            Interlocked.Increment(ref _profileRefreshes);
            _state.Post(() => ApplyProfile(pid, profile));
        }
        catch (Exception ex)
        {
            Log.Debug($"[chat] 刷新资料失败 pid={pid}: {ex.Message}");
        }
        finally
        {
            _state.Post(() =>
            {
                if (_routes.TryGetValue(pid, out var e)) e.RefreshPending = false;
            });
        }
    }

    private void ApplyProfile(long pid, RpcProfileResp profile)
    {
        if (!_routes.TryGetValue(pid, out var e)) return;
        e.Name = profile.Name ?? "";
        e.Level = profile.Level;
        e.ProfileAtMs = Environment.TickCount64;
    }

    // =================================================================
    //  定时任务
    // =================================================================

    private void Sweep()
    {
        _state.Post(() =>
        {
            long now = Environment.TickCount64;

            // 1) 路由 TTL：网关崩了没来得及 Leave 的兜底
            List<long> dead = null;
            foreach (var kv in _routes)
            {
                if (now - kv.Value.LastSeenMs <= _cfg.RouteTtlMs) continue;
                (dead ??= new List<long>()).Add(kv.Key);
            }

            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++) ApplyLeave(dead[i]);
                Log.Warn($"[chat] 路由 TTL 清理 {dead.Count} 个（网关未上报离开）");
            }

            // 2) 去重窗口 / 限流桶：只为在线玩家保留
            if (_dedupe.Count > _routes.Count)
            {
                List<long> gone = null;
                foreach (var pid in _dedupe.Keys)
                    if (!_routes.ContainsKey(pid)) (gone ??= new List<long>()).Add(pid);

                if (gone != null)
                    for (int i = 0; i < gone.Count; i++) _dedupe.Remove(gone[i]);
            }

            if (_rate.Count > _routes.Count)
            {
                List<long> gone = null;
                foreach (var pid in _rate.Keys)
                    if (!_routes.ContainsKey(pid)) (gone ??= new List<long>()).Add(pid);

                if (gone != null)
                    for (int i = 0; i < gone.Count; i++) _rate.Remove(gone[i]);
            }

            // 3) 过期禁言
            if (_muteUntil.Count > 0)
            {
                long nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                List<long> expired = null;

                foreach (var kv in _muteUntil)
                    if (kv.Value <= nowUnixMs) (expired ??= new List<long>()).Add(kv.Key);

                if (expired != null)
                {
                    for (int i = 0; i < expired.Count; i++) _muteUntil.Remove(expired[i]);
                    _mutedCount = _muteUntil.Count;
                }
            }

            // 4) 黑名单：数量过大时丢弃**离线玩家**的偏好（内存有界优先；P2 落库后不会再丢）
            const int blockCap = 20_000;
            if (_blocks.Count > blockCap)
            {
                List<long> gone = null;
                foreach (var pid in _blocks.Keys)
                    if (!_routes.ContainsKey(pid)) (gone ??= new List<long>()).Add(pid);

                if (gone != null)
                {
                    for (int i = 0; i < gone.Count; i++) _blocks.Remove(gone[i]);
                    Log.Warn($"[chat] 黑名单条目过多，清理离线玩家 {gone.Count} 个");
                }
            }
        });

        // 5) 公会成员长时间没同步成功 → 再要一次
        long nowMs = Environment.TickCount64;
        if (nowMs - _lastGuildSyncMs > GuildSyncAskIntervalMs) AskGuildSync();
    }

    private void LogStats()
    {
        // 统计要读 actor 状态（历史条数/scope 数），所以投回 actor 执行——
        // 从定时器线程直接读 Dictionary.Count 是数据竞争。
        _state.Post(() =>
        {
            try
            {
                Log.Info($"[chat] {Stats} " +
                         $"hist[world={_world.Count} scenes={_sceneRings.Count} " +
                         $"guilds={_guildRings.Count} private={_privateRings.Count}]");
            }
            catch (Exception ex)
            {
                Log.Debug($"[chat] stats 失败：{ex.Message}");
            }
        });
    }
}
