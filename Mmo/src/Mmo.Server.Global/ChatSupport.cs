using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

// =====================================================================
//  聊天的支撑结构：配置 / 环形历史 / 客户端消息去重 / 网关出口
// =====================================================================

/// <summary>聊天配置（<c>Configs/chat.json</c>，不存在时用默认值）。</summary>
public sealed class ChatConfig
{
    /// <summary>每个频道保留的历史条数。</summary>
    public int MaxHistoryPerChannel { get; set; } = 200;

    /// <summary>单条消息最大字符数（超出截断）。</summary>
    public int MaxContentLength { get; set; } = 200;

    /// <summary>在线路由的存活时间。网关有显式 Leave，这里只是"网关进程崩了"的兜底。</summary>
    public int RouteTtlMs { get; set; } = 600_000;

    /// <summary>路由里的名字/等级多久算"过期"（过期后异步向 Base 刷新，本次仍用旧值）。</summary>
    public int ProfileRefreshMs { get; set; } = 30_000;

    /// <summary>每玩家记住多少个 ClientMsgId 用于重发去重。</summary>
    public int ClientMsgWindow { get; set; } = 32;

    /// <summary>场景频道历史的 scope 上限（超出按最久未用淘汰）。</summary>
    public int MaxSceneScopes { get; set; } = 512;

    /// <summary>公会频道历史的 scope 上限。</summary>
    public int MaxGuildScopes { get; set; } = 2048;

    /// <summary>私聊会话（历史）数量上限。</summary>
    public int MaxPrivateScopes { get; set; } = 4096;

    /// <summary>出口队列深度：满了就丢弃并计数（聊天宁可丢也不堵 actor）。</summary>
    public int EgressQueue { get; set; } = 8192;

    // ---- P1 治理参数（先占位，P1 阶段启用）----

    /// <summary>每玩家令牌桶：容量 = 每秒补充数。</summary>
    public int PlayerMsgsPerSec { get; set; } = 2;

    /// <summary>世界频道全服每秒上限（超过直接丢弃并计数）。</summary>
    public int WorldMsgsPerSec { get; set; } = 5;

    /// <summary>禁言默认时长（秒），P1 管理接口用。</summary>
    public int DefaultMuteSeconds { get; set; } = 300;

    /// <summary>敏感词表，P1 启用。</summary>
    public string[] BannedWords { get; set; } = Array.Empty<string>();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ChatConfig Load(string baseDir)
    {
        foreach (var path in Candidates(baseDir))
        {
            try
            {
                if (!File.Exists(path)) continue;
                var cfg = JsonSerializer.Deserialize<ChatConfig>(File.ReadAllText(path), JsonOpts);
                if (cfg == null) continue;
                Log.Info($"[chat] 载入配置 {path}");
                return cfg;
            }
            catch (Exception ex)
            {
                Log.Warn($"[chat] 读取配置 {path} 失败（用默认值）：{ex.Message}");
            }
        }

        return new ChatConfig();
    }

    private static IEnumerable<string> Candidates(string baseDir)
    {
        yield return Path.Combine(baseDir, "Configs", "chat.json");
        yield return Path.Combine(baseDir, "chat.json");
        yield return Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "Configs", "chat.json"));
    }
}

/// <summary>
/// 一条在线路由。
/// <para>网关在选角成功后上报，断线/被踢时清除；Chat 只用它做两件事：
/// ① 找到玩家所在网关（投递地址）；② 给消息打"发送者快照"。</para>
/// </summary>
internal sealed class ChatRouteEntry
{
    public long PlayerId;
    public string Host = "";
    public int Port;

    /// <summary>0 = 还没进场景（此时不能发场景频道）。</summary>
    public long SceneKey;

    public string Name = "";
    public int Level;

    public long LastSeenMs;

    /// <summary>名字/等级最后一次确认的时间。</summary>
    public long ProfileAtMs;

    /// <summary>已经有一个异步刷新在跑，避免并发刷。</summary>
    public bool RefreshPending;
}

/// <summary>网关地址 + 引用计数（多少个在线会话在这台网关上）。</summary>
internal sealed class GatewayRef
{
    public string Host = "";
    public int Port;
    public int Count;
}

/// <summary>投递目标（值类型，出口线程只读快照，不碰 actor 状态）。</summary>
internal readonly struct ChatEndpoint
{
    public readonly string Host;
    public readonly int Port;

    public ChatEndpoint(string host, int port)
    {
        Host = host;
        Port = port;
    }

    public string Key => Host + ":" + Port;
}

/// <summary>一次发送的投递计划（actor 生成，出口线程执行）。</summary>
internal sealed class ChatDelivery
{
    public ChatMsgBody Msg;

    /// <summary>世界/场景：发给这些网关，由网关本地过滤。</summary>
    public ChatEndpoint[] Broadcast;

    /// <summary>公会/私聊：每个网关一组目标 pid。</summary>
    public List<(ChatEndpoint Endpoint, List<long> Pids)> Targets;
}

/// <summary>环形消息历史（只在 actor 线程上读写）。</summary>
public sealed class MessageRing
{
    private readonly List<ChatMsgBody> _lines = new();
    private readonly int _cap;

    public MessageRing(int cap) => _cap = Math.Max(1, cap);

    public int Count => _lines.Count;

    public void Add(ChatMsgBody msg)
    {
        _lines.Add(msg);
        if (_lines.Count > _cap) _lines.RemoveAt(0);
    }

    /// <summary>取最近 <paramref name="count"/> 条（ServerMsgId 升序），可带分页游标。</summary>
    public ChatMsgBody[] Snapshot(int count, long beforeId)
    {
        if (count <= 0) count = 20;
        if (count > _cap) count = _cap;

        int end = _lines.Count;
        if (beforeId > 0)
        {
            end = 0;
            while (end < _lines.Count && _lines[end].ServerMsgId < beforeId) end++;
        }

        int start = Math.Max(0, end - count);
        var result = new ChatMsgBody[end - start];
        for (int i = 0; i < result.Length; i++) result[i] = _lines[start + i];
        return result;
    }

    /// <summary>下一页游标：返回的这一页里最老的那条 id（还有更早的才有意义）。</summary>
    public long NextCursor(int returned, long beforeId)
    {
        int end = _lines.Count;
        if (beforeId > 0)
        {
            end = 0;
            while (end < _lines.Count && _lines[end].ServerMsgId < beforeId) end++;
        }

        if (returned <= 0 || end - returned <= 0) return 0;
        return _lines[end - returned].ServerMsgId;
    }
}

/// <summary>带 LRU 淘汰的 scope 容器（场景/公会按 id 分片历史）。</summary>
internal sealed class ScopeRing
{
    public readonly MessageRing Ring;
    public long LastUsedMs;

    public ScopeRing(int cap, long now)
    {
        Ring = new MessageRing(cap);
        LastUsedMs = now;
    }
}

/// <summary>每玩家的 ClientMsgId 去重窗口。</summary>
public sealed class DedupeWindow
{
    private readonly Queue<long> _order = new();
    private readonly Dictionary<long, long> _map = new();   // clientMsgId → serverMsgId
    private readonly int _cap;

    public DedupeWindow(int cap) => _cap = Math.Max(1, cap);

    public bool TryGet(long clientMsgId, out long serverMsgId) => _map.TryGetValue(clientMsgId, out serverMsgId);

    public void Add(long clientMsgId, long serverMsgId)
    {
        if (clientMsgId == 0) return;

        if (_map.ContainsKey(clientMsgId)) return;

        _map[clientMsgId] = serverMsgId;
        _order.Enqueue(clientMsgId);

        while (_order.Count > _cap)
        {
            long old = _order.Dequeue();
            _map.Remove(old);
        }
    }
}

/// <summary>
/// 聊天的投递出口：actor 只负责"生成计划"，真正的 RPC 在这里做。
/// <para>为什么单独一条线程：投递要发网络 RPC，**绝不能占用 actor**；
/// 同时单消费者保证世界频道的消息按 <c>ServerMsgId</c> 顺序发出。</para>
/// </summary>
internal sealed class ChatEgress : IDisposable
{
    private readonly Channel<ChatDelivery> _queue;
    private readonly Task _worker;
    private readonly CancellationTokenSource _cts = new();

    private long _posted;
    private long _delivered;
    private long _failed;
    private long _dropped;
    private long _batches;

    public ChatEgress(int capacity)
    {
        _queue = System.Threading.Channels.Channel.CreateBounded<ChatDelivery>(
            new System.Threading.Channels.BoundedChannelOptions(Math.Max(64, capacity))
            {
                SingleReader = true,
                SingleWriter = false,
                // Wait 模式：TryWrite 在满载时返回 false，才能统计"丢弃"。
                // DropWrite 模式下 TryWrite 恒为 true，丢失会被静默吞掉。
                FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait,
            });

        _worker = Task.Run(RunAsync);
    }

    public bool Post(ChatDelivery plan)
    {
        if (plan == null) return false;

        if (_queue.Writer.TryWrite(plan))
        {
            Interlocked.Increment(ref _posted);
            return true;
        }

        Interlocked.Increment(ref _dropped);
        return false;
    }

    private async Task RunAsync()
    {
        await foreach (var plan in _queue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
        {
            try
            {
                await DeliverAsync(plan).ConfigureAwait(false);
                Interlocked.Increment(ref _delivered);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _failed);
                Log.Warn($"[chat] 投递失败 msgId={plan.Msg?.ServerMsgId}: {ex.Message}");
            }
        }
    }

    private async Task DeliverAsync(ChatDelivery plan)
    {
        // 同一帧只编码一次：广播走事件（网关自己编码），定向走已编码 body。
        byte[] body = null;

        if (plan.Broadcast != null)
        {
            var evt = new ChatBroadcastEvt { Msg = plan.Msg };
            for (int i = 0; i < plan.Broadcast.Length; i++)
            {
                var ep = plan.Broadcast[i];
                try
                {
                    await RpcClient.ForEndpoint("gatewayrpc", ep.Host, ep.Port)
                        .PostAsync(RpcMethod.ChatBroadcast, evt).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _failed);
                    Log.Warn($"[chat] 广播到网关 {ep.Key} 失败：{ex.Message}");
                }
            }
        }

        if (plan.Targets == null || plan.Targets.Count == 0) return;

        body = RpcCodec.Serialize(new ResChatMessage { Msg = plan.Msg });
        if (body.Length == 0) return;

        for (int t = 0; t < plan.Targets.Count; t++)
        {
            var (ep, pids) = plan.Targets[t];
            await SendTargetedAsync(ep, pids, body).ConfigureAwait(false);
        }
    }

    /// <summary>按 56KB 预算切批，把同一帧投给一批 pid（复用同一个 body 数组）。</summary>
    private async Task SendTargetedAsync(ChatEndpoint ep, List<long> pids, byte[] body)
    {
        var client = RpcClient.ForEndpoint("gatewayrpc", ep.Host, ep.Port);

        var items = new List<GatewayPushItem>(Math.Min(pids.Count, 64));
        int bytes = 0;

        for (int i = 0; i < pids.Count; i++)
        {
            if (items.Count > 0 && !PushBatchBudget.CanAppend(bytes, body.Length))
            {
                await FlushAsync(client, items).ConfigureAwait(false);
                items = new List<GatewayPushItem>(Math.Min(pids.Count - i, 64));
                bytes = 0;
            }

            items.Add(new GatewayPushItem
            {
                PlayerId = pids[i],
                MsgId = Msg.ResChatMessage,
                Body = body,
                BodyLen = body.Length,
            });
            bytes += PushBatchBudget.ItemBytes(body.Length);
        }

        if (items.Count > 0) await FlushAsync(client, items).ConfigureAwait(false);
    }

    private async Task FlushAsync(RpcClient client, List<GatewayPushItem> items)
    {
        var batch = new GatewayPushBatch { Items = items.ToArray() };
        Interlocked.Increment(ref _batches);

        try
        {
            await client.PostAsync(RpcMethod.GatewayPush, batch).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failed);
            Log.Warn($"[chat] 定向投递失败：{ex.Message}");
        }
    }

    public string Stats =>
        $"q={_queue.Reader.Count} posted={Interlocked.Read(ref _posted)} " +
        $"delivered={Interlocked.Read(ref _delivered)} batches={Interlocked.Read(ref _batches)} " +
        $"failed={Interlocked.Read(ref _failed)} dropped={Interlocked.Read(ref _dropped)}";

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _queue.Writer.TryComplete(); } catch { }
    }
}
