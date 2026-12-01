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
        [Msg.ReqMailSend]  = new() { Service = "trade", Method = RpcMethod.MailSend,  ResponseMsgId = Msg.ResMailSend,  ResponseType = typeof(ResMail) },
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

        // ---- 拍卖托管：上架就从背包扣走物品（设计：上架即扣，下架/成交才寄回）----
        if (msgId == Msg.ReqAuctionSell && msg is ReqAuctionSell sell)
        {
            if (_assets == null) { SendError(session, msgId, ErrorCode.SystemErr); return; }

            int tid = 0, num = 0;
            int escrow = TryEscrow(session.PlayerId, sell.InstanceId, out tid, out num);
            if (escrow != ErrorCode.Ok)
            {
                Log.Warn($"[trade] 上架失败（托管）：player={pid} inst={sell.InstanceId} code={escrow}");
                SendError(session, msgId, escrow);
                return;
            }

            sell.Tid = tid;
            sell.Num = num;
            Log.Info($"[trade] 托管上架 player={pid} inst={sell.InstanceId} tid={tid} x{num} price={sell.Price}");
        }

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

                // ---- 邮件领取：真正把东西发给玩家（幂等由 Trade 侧 status 保证）----
                if (typed is ResMail mail && mail.Code == 0 && mail.MailId > 0)
                    GrantMail(pid, mail, trace);
            }
            catch (Exception ex)
            {
                Log.Error($"[gateway] 转发 {route.Service}/{route.Method} 异常 trace={trace}", ex);
                SendError(session, msgId, ErrorCode.SystemErr);
            }
        });
    }

    /// <summary>幂等的方法才能重试（查询类 + 带 OpId 的写）。</summary>
    /// <summary>把物品从背包扣走（托管）。返回 tid/num。</summary>
    private int TryEscrow(long playerId, long instanceId, out int tid, out int num)
    {
        tid = 0; num = 0;

        var bag = _assets.GetBackpack(playerId);
        if (bag?.Items == null) return ErrorCode.ItemNotFound;

        foreach (var it in bag.Items)
        {
            if (it.InstanceId != instanceId) continue;
            if (it.EquipSlot != 0) return ErrorCode.CannotEquip;   // 已装备的不能上架

            tid = it.Tid;
            num = it.Num;
            return _assets.Destroy(playerId, instanceId, num, Trace.Next());
        }

        return ErrorCode.ItemNotFound;
    }

    /// <summary>领取邮件附件。</summary>
    private void GrantMail(long playerId, ResMail mail, string trace)
    {
        if (_assets == null) return;

        if (mail.Coin > 0)
        {
            int c = _assets.AddCoin(playerId, mail.Coin, "mail_claim", trace);
            Log.Info($"[mail] claim coin player={playerId} +{mail.Coin} code={c} trace={trace}");
        }

        if (mail.ItemTid > 0 && mail.ItemNum > 0)
        {
            int c = _assets.AddItem(playerId, mail.ItemTid, mail.ItemNum, "mail_claim", trace);
            Log.Info($"[mail] claim item player={playerId} tid={mail.ItemTid} x{mail.ItemNum} code={c} trace={trace}");
        }
    }

    private static bool IsIdempotent(RpcMethod m) => m switch
    {
        RpcMethod.FriendList or RpcMethod.GuildInfo or RpcMethod.RankTop
            or RpcMethod.AuctionList or RpcMethod.MailList or RpcMethod.ChatHistory => true,
        _ => false,
    };

    private static IMessage DecodeResponse(Type type, byte[] payload)
    {
        // ⚠️ protobuf 会把"所有字段都是默认值"的消息序列化成 0 字节。
        // 这时不能当成失败——要返回一个默认实例（例如 ResFriend{Code=0}）。
        if (payload == null || payload.Length == 0)
            return (IMessage)Activator.CreateInstance(type);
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
