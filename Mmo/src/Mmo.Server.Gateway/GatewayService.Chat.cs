using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using Mmo.Server.Gateway.Sessions;

namespace Mmo.Server.Gateway;

/// <summary>
/// 网关的**聊天**部分：在线路由上报 + 频道事件 fan-out + 玩家资料查询。
///
/// <para>
/// 世界/场景频道的消息不由 Chat 逐人推送——Chat 只发 **1 条频道事件**，
/// 网关在这里本地过滤后广播。10 万在线时这是"能不能扛住"的关键：
/// 让 Chat 自己 fan-out 需要约 18 核，本地广播只要约 2 核。
/// </para>
/// </summary>
public sealed partial class GatewayService
{
    /// <summary>
    /// 频道事件队列：RPC 派发线程只做 <c>TryWrite</c>（O(1)），
    /// 广播（遍历本地会话 + 一次编码）放到独立 worker，避免拖慢 RPC 车道。
    /// </summary>
    private readonly System.Threading.Channels.Channel<ChatMsgBody> _chatQueue =
        System.Threading.Channels.Channel.CreateBounded<ChatMsgBody>(
            new System.Threading.Channels.BoundedChannelOptions(4096)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait,
            });

    private Task _chatLoop;

    private long _chatEvents;
    private long _chatDropped;
    private long _chatFrames;
    private long _chatFanoutTicks;
    private long _chatFanoutMaxTicks;

    /// <summary>路由续约间隔：Chat 重启后靠它把在线表补回来（Chat 侧 TTL 是 10 分钟）。</summary>
    private const int ChatRenewIntervalMs = 300_000;

    private long _lastChatRenewMs;

    public string ChatStats
    {
        get
        {
            double f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
            long ev = Interlocked.Read(ref _chatEvents);
            double avg = ev <= 0 ? 0 : Interlocked.Read(ref _chatFanoutTicks) / f / ev;
            double max = Interlocked.Read(ref _chatFanoutMaxTicks) / f;
            return $"events={ev} dropped={Interlocked.Read(ref _chatDropped)} " +
                   $"frames={Interlocked.Read(ref _chatFrames)} " +
                   $"fanoutAvgMs={avg:F3} fanoutMaxMs={max:F1} q={_chatQueue.Reader.Count}";
        }
    }

    public void StartChatFanout() => _chatLoop ??= Task.Run(ChatFanoutLoopAsync);

    /// <summary>Chat → 网关：一条频道事件（RPC 处理器线程调用，必须 O(1) 返回）。</summary>
    public void OnChatBroadcast(ChatBroadcastEvt evt)
    {
        var msg = evt?.Msg;
        if (msg == null) return;

        Interlocked.Increment(ref _chatEvents);

        if (!_chatQueue.Writer.TryWrite(msg))
        {
            Interlocked.Increment(ref _chatDropped);
            Log.Debug($"[chat-push] 事件队列满，丢弃 msgId={msg.ServerMsgId}");
        }
    }

    private async Task ChatFanoutLoopAsync()
    {
        await foreach (var msg in _chatQueue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { Fanout(msg); }
            catch (Exception ex) { Log.Warn($"[chat-push] fan-out 失败 msgId={msg.ServerMsgId}: {ex.Message}"); }
        }
    }

    /// <summary>
    /// 编码一次，所有人共享同一个 <c>byte[]</c>。
    /// <para>
    /// 注意 <c>SendCritical(frame)</c> 的 <c>pooled</c> 必须是 false：
    /// 共享数组不能归还到 ArrayPool，否则别的会话还在用它。
    /// </para>
    /// </summary>
    private void Fanout(ChatMsgBody msg)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();

        var frame = EncodeFrame(Msg.ResChatMessage, new ResChatMessage { Msg = msg });
        if (frame == null) return;

        int n = 0;

        if (msg.Channel == ChatChannel.Scene)
        {
            long sceneKey = msg.SceneKey;
            if (sceneKey == 0) return;

            foreach (var s in _sessions.All)
            {
                if (s.PlayerId == 0 || s.Conn == null || s.Conn.IsClosed) continue;
                if (s.SceneKey != sceneKey) continue;
                if (s.Conn.SendCritical(frame)) n++;
            }
        }
        else
        {
            foreach (var s in _sessions.All)
            {
                if (s.PlayerId == 0 || s.Conn == null || s.Conn.IsClosed) continue;
                if (s.Conn.SendCritical(frame)) n++;
            }
        }

        long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        Interlocked.Add(ref _chatFrames, n);
        Interlocked.Add(ref _chatFanoutTicks, dt);

        long prev;
        while (dt > (prev = Interlocked.Read(ref _chatFanoutMaxTicks)))
            if (Interlocked.CompareExchange(ref _chatFanoutMaxTicks, dt, prev) == prev) break;
    }

    // =================================================================
    //  在线路由上报（选角 / 进图 / 断线 / 周期续约）
    // =================================================================

    /// <summary>上报一个玩家的聊天路由。选角成功、进图成功后各调用一次。</summary>
    private async Task SendChatRouteAsync(Session session)
    {
        if (session.PlayerId == 0 || session.Conn == null) return;

        try
        {
            await RpcClient.For("chat").PostAsync(RpcMethod.ChatRoute, new RpcChatRouteBatch
            {
                Entries = new[] { BuildRoute(session) },
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"[gateway] ChatRoute 上报失败 pid={session.PlayerId}: {ex.Message}");
        }
    }

    /// <summary>
    /// 上下线通知 Center（好友列表的在线状态靠它）。
    /// <para>和聊天路由用的是同一份"会话里的名字"，所以不用额外查库。</para>
    /// </summary>
    private void NotifyCenterOnline(Session session, bool online)
    {
        if (session == null || session.PlayerId == 0) return;

        try
        {
            _ = RpcClient.For("center").PostAsync(RpcMethod.FriendOnline, new RpcFriendOnline
            {
                PlayerId = session.PlayerId,
                Name = session.Name ?? "",
                Level = session.Level,
                Online = online,
            });
        }
        catch (Exception ex)
        {
            Log.Debug($"[gateway] FriendOnline 上报失败 pid={session.PlayerId}: {ex.Message}");
        }
    }

    /// <summary>下线/被踢：清掉 Chat 的在线路由。</summary>
    private void SendChatLeave(Session session)
    {
        if (session == null || session.PlayerId == 0) return;

        try
        {
            _ = RpcClient.For("chat").PostAsync(RpcMethod.ChatLeave, new RpcChatLeave
            {
                PlayerId = session.PlayerId,
                Host = _scenes.PushHost,
                Port = _scenes.PushPort,
            });
        }
        catch (Exception ex)
        {
            Log.Debug($"[gateway] ChatLeave 失败 pid={session.PlayerId}: {ex.Message}");
        }
    }

    private RpcChatRoute BuildRoute(Session s) => new()
    {
        PlayerId = s.PlayerId,
        Host = _scenes.PushHost,
        Port = _scenes.PushPort,
        SceneKey = s.SceneKey,
        Name = s.Name ?? "",
        Level = s.Level,
    };

    /// <summary>
    /// 周期续约：把本机所有在线会话的聊天路由整批重报一次。
    /// <para>
    /// 为什么需要：Chat 是内存态，重启后在线表是空的；玩家不会重新选角，
    /// 所以只能由网关兜底补报。5 分钟一次，开销可以忽略。
    /// </para>
    /// </summary>
    private async Task RenewChatRoutesAsync()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastChatRenewMs) < ChatRenewIntervalMs) return;
        Interlocked.Exchange(ref _lastChatRenewMs, now);

        var client = RpcClient.For("chat");
        var entries = new List<RpcChatRoute>(512);
        int total = 0;

        foreach (var s in _sessions.All)
        {
            if (s.PlayerId == 0 || s.Conn == null || s.Conn.IsClosed) continue;

            entries.Add(BuildRoute(s));
            if (entries.Count < 500) continue;

            total += entries.Count;
            await PostRouteBatchAsync(client, entries).ConfigureAwait(false);
            entries = new List<RpcChatRoute>(512);
        }

        if (entries.Count > 0)
        {
            total += entries.Count;
            await PostRouteBatchAsync(client, entries).ConfigureAwait(false);
        }

        if (total > 0) Log.Info($"[gateway] 聊天路由续约 {total} 个");
    }

    private static async Task PostRouteBatchAsync(RpcClient client, List<RpcChatRoute> entries)
    {
        try
        {
            await client.PostAsync(RpcMethod.ChatRoute, new RpcChatRouteBatch { Entries = entries.ToArray() })
                        .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"[gateway] ChatRoute 续约失败：{ex.Message}");
        }
    }

    // =================================================================
    //  玩家资料（点名字看资料）
    // =================================================================

    private async Task HandlePlayerProfileAsync(Session session, ReqPlayerProfile req)
    {
        if (!session.ProfileLimiter.TryTake())
        {
            Send(session, Msg.ResPlayerProfile, new ResPlayerProfile
            {
                Code = ErrorCode.RateLimited,
                PlayerId = req.TargetPid,
                Message = "查询太快",
            });
            return;
        }

        if (req.TargetPid <= 0)
        {
            Send(session, Msg.ResPlayerProfile, new ResPlayerProfile
            {
                Code = ErrorCode.InvalidParam,
                Message = "目标无效",
            });
            return;
        }

        try
        {
            // Base 有基础资料（离线可查），Center 有公会——并行取，别串行等待。
            var baseTask = RpcClient.For("base").CallAsync(RpcMethod.PlayerProfile,
                new RpcProfileReq { TargetPid = req.TargetPid }, 2000);

            var guildTask = RpcClient.For("center").CallAsync(RpcMethod.GuildOfPlayer,
                new RpcGuildOfPlayerReq { TargetPid = req.TargetPid }, 2000);

            await Task.WhenAll(baseTask, guildTask).ConfigureAwait(false);

            var baseResp = RpcCodec.Deserialize<RpcProfileResp>(baseTask.Result.Payload);
            int baseCode = baseResp?.Code ?? ErrorCode.PlayerNotFound;

            if (baseCode != ErrorCode.Ok)
            {
                Send(session, Msg.ResPlayerProfile, new ResPlayerProfile
                {
                    Code = baseCode,
                    PlayerId = req.TargetPid,
                    Message = "角色不存在",
                });
                return;
            }

            var g = RpcCodec.Deserialize<RpcGuildOfPlayerResp>(guildTask.Result.Payload);

            Send(session, Msg.ResPlayerProfile, new ResPlayerProfile
            {
                Code = ErrorCode.Ok,
                PlayerId = baseResp.PlayerId,
                Name = baseResp.Name ?? "",
                Level = baseResp.Level,
                Job = baseResp.Job,
                GuildId = g?.Code == 0 ? g.GuildId : 0,
                GuildName = g?.Code == 0 ? g.GuildName ?? "" : "",
                GuildPosition = g?.Code == 0 ? g.Position : (byte)0,
                MapId = baseResp.MapId,
            });
        }
        catch (Exception ex)
        {
            Log.Error($"[gateway] 查询资料失败 pid={req.TargetPid}", ex);
            Send(session, Msg.ResPlayerProfile, new ResPlayerProfile
            {
                Code = ErrorCode.SystemErr,
                PlayerId = req.TargetPid,
                Message = "查询失败",
            });
        }
    }
}
