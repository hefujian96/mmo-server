using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using Mmo.Server.Gateway.Sessions;

namespace Mmo.Server.Gateway;

/// <summary>
/// M4：把游戏消息转发到全局服务（center / trade / chat）。
/// <para>
/// 用一张映射表代替 N 个手写 Handler：
/// msgId → (服务名, RPC 方法, 响应消息号, 响应类型)
/// </para>
/// </summary>
public sealed partial class GatewayService
{
    private sealed class GlobalRoute
    {
        public string Service;
        public RpcMethod Method;
        public uint ResponseMsgId;
        public Type ResponseType;
    }

    private static readonly Dictionary<uint, GlobalRoute> GatewayGlobalMap = new()
    {
        // ---- Chat ----
        [Msg.ReqChatSend]    = new() { Service = "chat", Method = RpcMethod.ChatSend,    ResponseMsgId = Msg.ResChatSend,    ResponseType = typeof(ResChat) },
        [Msg.ReqChatHistory] = new() { Service = "chat", Method = RpcMethod.ChatHistory, ResponseMsgId = Msg.ResChatHistory, ResponseType = typeof(ResChat) },

        // ---- 好友 ----
        [Msg.ReqFriendAdd]    = new() { Service = "center", Method = RpcMethod.FriendAdd,    ResponseMsgId = Msg.ResFriendAdd,    ResponseType = typeof(ResFriend) },
        [Msg.ReqFriendRemove] = new() { Service = "center", Method = RpcMethod.FriendRemove, ResponseMsgId = Msg.ResFriendRemove, ResponseType = typeof(ResFriend) },
        [Msg.ReqFriendList]   = new() { Service = "center", Method = RpcMethod.FriendList,   ResponseMsgId = Msg.ResFriendList,   ResponseType = typeof(ResFriend) },

        // ---- 公会 ----
        [Msg.ReqGuildCreate] = new() { Service = "center", Method = RpcMethod.GuildCreate, ResponseMsgId = Msg.ResGuildCreate, ResponseType = typeof(ResGuild) },
        [Msg.ReqGuildJoin]   = new() { Service = "center", Method = RpcMethod.GuildApply,  ResponseMsgId = Msg.ResGuildJoin,   ResponseType = typeof(ResGuild) },
        [Msg.ReqGuildLeave]  = new() { Service = "center", Method = RpcMethod.GuildLeave,  ResponseMsgId = Msg.ResGuildLeave,  ResponseType = typeof(ResGuild) },
        [Msg.ReqGuildInfo]   = new() { Service = "center", Method = RpcMethod.GuildInfo,   ResponseMsgId = Msg.ResGuildInfo,   ResponseType = typeof(ResGuild) },

        // ---- 排行 ----
        [Msg.ReqRankTop] = new() { Service = "center", Method = RpcMethod.RankTop, ResponseMsgId = Msg.ResRankTop, ResponseType = typeof(ResRank) },

        // ---- 拍卖 ----
        [Msg.ReqAuctionList]   = new() { Service = "trade", Method = RpcMethod.AuctionList,   ResponseMsgId = Msg.ResAuctionList,   ResponseType = typeof(ResAuction) },
        [Msg.ReqAuctionSell]   = new() { Service = "trade", Method = RpcMethod.AuctionSell,   ResponseMsgId = Msg.ResAuctionSell,   ResponseType = typeof(ResAuction) },
        [Msg.ReqAuctionBuy]    = new() { Service = "trade", Method = RpcMethod.AuctionBuy,    ResponseMsgId = Msg.ResAuctionBuy,    ResponseType = typeof(ResAuction) },
        [Msg.ReqAuctionCancel] = new() { Service = "trade", Method = RpcMethod.AuctionCancel, ResponseMsgId = Msg.ResAuctionCancel, ResponseType = typeof(ResAuction) },

        // ---- 邮件 ----
        [Msg.ReqMailList]  = new() { Service = "trade", Method = RpcMethod.MailList,  ResponseMsgId = Msg.ResMailList,  ResponseType = typeof(ResMail) },
        [Msg.ReqMailClaim] = new() { Service = "trade", Method = RpcMethod.MailClaim, ResponseMsgId = Msg.ResMailClaim, ResponseType = typeof(ResMail) },
    };

    private void HandleGlobal(Session session, uint msgId, IMessage msg)
    {
        if (!GatewayGlobalMap.TryGetValue(msgId, out var route)) return;

        if (session.State < SessionState.InBase)
        {
            SendError(session, msgId, ErrorCode.InvalidState);
            return;
        }

        long pid = session.PlayerId;
        string trace = Trace.Next();

        _ = Task.Run(async () =>
        {
            try
            {
                // 幂等键：玩家 + 消息 + trace。写操作靠它去重。
                string opId = $"pid:{pid}|op:{trace}";

                var resp = await RpcClient.For(route.Service)
                    .CallAsync(route.Method, msg, timeoutMs: 3000,
                               idempotent: IsIdempotent(route.Method), opId: opId, traceId: trace)
                    .ConfigureAwait(false);

                if (resp.Code != 0)
                {
                    Log.Warn($"[gateway] rpc {route.Service}/{route.Method} 失败 code={resp.Code} {resp.Error} trace={trace}");
                    SendError(session, msgId, resp.Code);
                    return;
                }

                var typed = DecodeResponse(route.ResponseType, resp.Payload);
                if (typed != null) Send(session, route.ResponseMsgId, typed);
            }
            catch (Exception ex)
            {
                Log.Error($"[gateway] 转发 {route.Service}/{route.Method} 异常 trace={trace}", ex);
                SendError(session, msgId, ErrorCode.SystemErr);
            }
        });
    }

    /// <summary>幂等的方法才能重试（查询类 + 带 OpId 的写）。</summary>
    private static bool IsIdempotent(RpcMethod m) => m switch
    {
        RpcMethod.FriendList or RpcMethod.GuildInfo or RpcMethod.RankTop
            or RpcMethod.AuctionList or RpcMethod.MailList or RpcMethod.ChatHistory => true,
        _ => false,
    };

    private static IMessage DecodeResponse(Type type, byte[] payload)
    {
        if (payload == null || payload.Length == 0) return null;
        try
        {
            using var ms = new System.IO.MemoryStream(payload);
            return ProtoBuf.Serializer.Deserialize(type, ms) as IMessage;
        }
        catch (Exception ex)
        {
            Log.Warn($"[gateway] 响应反序列化失败: {ex.Message}");
            return null;
        }
    }

    private void SendError(Session session, uint reqMsgId, int code)
    {
        // 用对应响应号回一个只有 Code 的包
        var route = GatewayGlobalMap[reqMsgId];
        var empty = (IMessage)Activator.CreateInstance(route.ResponseType);
        var prop = route.ResponseType.GetProperty("Code");
        prop?.SetValue(empty, code);
        Send(session, route.ResponseMsgId, empty);
    }
}
