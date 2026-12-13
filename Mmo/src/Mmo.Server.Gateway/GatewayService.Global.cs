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
/// 网关的**纯转发层**。
/// <para>
/// 这里只做三件事：
/// ① 把 msgId 映射到「哪个服务 / 哪个方法」
/// ② 带上调用者身份（pid/acc/trace）发一次 RPC
/// ③ 把响应原样回给客户端
/// </para>
/// <para>
/// **不做**：业务规则校验、资产操作、跨服务编排——那些都在服务侧。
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
        public bool Idempotent;
    }

    private static readonly Dictionary<uint, GlobalRoute> GatewayGlobalMap = new()
    {
        // ---- Chat ----
        [Msg.ReqChatSend]    = new() { Service = "chat", Method = RpcMethod.ChatSend,    ResponseMsgId = Msg.ResChatSend,    ResponseType = typeof(ResChatSend) },
        [Msg.ReqChatHistory] = new() { Service = "chat", Method = RpcMethod.ChatHistory, ResponseMsgId = Msg.ResChatHistory, ResponseType = typeof(ResChatHistory), Idempotent = true },
        [Msg.ReqChatBlock]   = new() { Service = "chat", Method = RpcMethod.ChatBlock,   ResponseMsgId = Msg.ResChatBlock,   ResponseType = typeof(ResChatBlock) },
        [Msg.ReqChatBlockList] = new() { Service = "chat", Method = RpcMethod.ChatBlockList, ResponseMsgId = Msg.ResChatBlockList, ResponseType = typeof(ResChatBlockList), Idempotent = true },

        // ---- 好友 ----
        [Msg.ReqFriendAdd]    = new() { Service = "center", Method = RpcMethod.FriendAdd,    ResponseMsgId = Msg.ResFriendAdd,    ResponseType = typeof(ResFriend) },
        [Msg.ReqFriendApprove] = new() { Service = "center", Method = RpcMethod.FriendApprove, ResponseMsgId = Msg.ResFriendApprove, ResponseType = typeof(ResFriend) },
        [Msg.ReqFriendApplyList] = new() { Service = "center", Method = RpcMethod.FriendApplyList, ResponseMsgId = Msg.ResFriendApplyList, ResponseType = typeof(ResFriendApplies), Idempotent = true },
        [Msg.ReqFriendRemark] = new() { Service = "center", Method = RpcMethod.FriendRemark, ResponseMsgId = Msg.ResFriendRemark, ResponseType = typeof(ResFriend) },
        [Msg.ReqFriendBlock] = new() { Service = "center", Method = RpcMethod.FriendBlock, ResponseMsgId = Msg.ResFriendBlock, ResponseType = typeof(ResFriend) },
        [Msg.ReqFriendBlockList] = new() { Service = "center", Method = RpcMethod.FriendBlockList, ResponseMsgId = Msg.ResFriendBlockList, ResponseType = typeof(ResSocialBlocks), Idempotent = true },
        [Msg.ReqFriendRemove] = new() { Service = "center", Method = RpcMethod.FriendRemove, ResponseMsgId = Msg.ResFriendRemove, ResponseType = typeof(ResFriend) },
        [Msg.ReqFriendList]   = new() { Service = "center", Method = RpcMethod.FriendList,   ResponseMsgId = Msg.ResFriendList,   ResponseType = typeof(ResFriend), Idempotent = true },

        // ---- 公会 ----
        [Msg.ReqGuildCreate] = new() { Service = "center", Method = RpcMethod.GuildCreate, ResponseMsgId = Msg.ResGuildCreate, ResponseType = typeof(ResGuild) },
        [Msg.ReqGuildJoin]   = new() { Service = "center", Method = RpcMethod.GuildApply,  ResponseMsgId = Msg.ResGuildJoin,   ResponseType = typeof(ResGuild) },
        [Msg.ReqGuildLeave]  = new() { Service = "center", Method = RpcMethod.GuildLeave,  ResponseMsgId = Msg.ResGuildLeave,  ResponseType = typeof(ResGuild) },
        [Msg.ReqGuildInfo]   = new() { Service = "center", Method = RpcMethod.GuildInfo,   ResponseMsgId = Msg.ResGuildInfo,   ResponseType = typeof(ResGuild), Idempotent = true },
        [Msg.ReqGuildApprove] = new() { Service = "center", Method = RpcMethod.GuildApprove, ResponseMsgId = Msg.ResGuildApprove, ResponseType = typeof(ResGuild) },
        [Msg.ReqGuildApplyList] = new() { Service = "center", Method = RpcMethod.GuildApplyList, ResponseMsgId = Msg.ResGuildApplyList, ResponseType = typeof(ResGuildApplies), Idempotent = true },
        [Msg.ReqGuildKick] = new() { Service = "center", Method = RpcMethod.GuildKick, ResponseMsgId = Msg.ResGuildKick, ResponseType = typeof(ResGuild) },
        [Msg.ReqGuildSetPosition] = new() { Service = "center", Method = RpcMethod.GuildSetPosition, ResponseMsgId = Msg.ResGuildSetPosition, ResponseType = typeof(ResGuild) },
        [Msg.ReqGuildSetNotice] = new() { Service = "center", Method = RpcMethod.GuildSetNotice, ResponseMsgId = Msg.ResGuildSetNotice, ResponseType = typeof(ResGuild) },

        // ---- 队伍 ----
        [Msg.ReqTeamCreate] = new() { Service = "center", Method = RpcMethod.TeamCreate, ResponseMsgId = Msg.ResTeamCreate, ResponseType = typeof(ResTeam) },
        [Msg.ReqTeamInvite] = new() { Service = "center", Method = RpcMethod.TeamInvite, ResponseMsgId = Msg.ResTeamInvite, ResponseType = typeof(ResTeam) },
        [Msg.ReqTeamLeave] = new() { Service = "center", Method = RpcMethod.TeamLeave, ResponseMsgId = Msg.ResTeamLeave, ResponseType = typeof(ResTeam) },
        [Msg.ReqTeamKick] = new() { Service = "center", Method = RpcMethod.TeamKick, ResponseMsgId = Msg.ResTeamKick, ResponseType = typeof(ResTeam) },
        [Msg.ReqTeamInfo] = new() { Service = "center", Method = RpcMethod.TeamInfo, ResponseMsgId = Msg.ResTeamInfo, ResponseType = typeof(ResTeam), Idempotent = true },
        [Msg.ReqTeamSetLeader] = new() { Service = "center", Method = RpcMethod.TeamSetLeader, ResponseMsgId = Msg.ResTeamSetLeader, ResponseType = typeof(ResTeam) },

        // ---- 排行 ----
        [Msg.ReqRankTop] = new() { Service = "center", Method = RpcMethod.RankTop, ResponseMsgId = Msg.ResRankTop, ResponseType = typeof(ResRank), Idempotent = true },
        [Msg.ReqRankMyRank] = new() { Service = "center", Method = RpcMethod.RankMyRank, ResponseMsgId = Msg.ResRankMyRank, ResponseType = typeof(ResRankMyRank), Idempotent = true },

        // ---- 拍卖 ----
        [Msg.ReqAuctionList]   = new() { Service = "trade", Method = RpcMethod.AuctionList,   ResponseMsgId = Msg.ResAuctionList,   ResponseType = typeof(ResAuction), Idempotent = true },
        [Msg.ReqAuctionSell]   = new() { Service = "trade", Method = RpcMethod.AuctionSell,   ResponseMsgId = Msg.ResAuctionSell,   ResponseType = typeof(ResAuction) },
        [Msg.ReqAuctionBuy]    = new() { Service = "trade", Method = RpcMethod.AuctionBuy,    ResponseMsgId = Msg.ResAuctionBuy,    ResponseType = typeof(ResAuction) },
        [Msg.ReqAuctionCancel] = new() { Service = "trade", Method = RpcMethod.AuctionCancel, ResponseMsgId = Msg.ResAuctionCancel, ResponseType = typeof(ResAuction) },
        [Msg.ReqAuctionBid] = new() { Service = "trade", Method = RpcMethod.AuctionBid, ResponseMsgId = Msg.ResAuctionBid, ResponseType = typeof(ResAuctionBid) },

        // ---- 物品 ----
        [Msg.ReqPullBackpack] = new() { Service = "base", Method = RpcMethod.Backpack,    ResponseMsgId = Msg.ResBackpack,    ResponseType = typeof(ResBackpack), Idempotent = true },
        [Msg.ReqEquip]        = new() { Service = "base", Method = RpcMethod.Equip,       ResponseMsgId = Msg.ResEquip,       ResponseType = typeof(ResEquip) },
        [Msg.ReqUnequip]      = new() { Service = "base", Method = RpcMethod.Unequip,     ResponseMsgId = Msg.ResUnequip,     ResponseType = typeof(ResUnequip) },
        [Msg.ReqDestroyItem]  = new() { Service = "base", Method = RpcMethod.DestroyItem, ResponseMsgId = Msg.ResDestroyItem, ResponseType = typeof(ResDestroyItem) },

        // ---- P0：商店 / 强化 / 签到 ----
        [Msg.ReqShopList] = new() { Service = "shop", Method = RpcMethod.ShopList, ResponseMsgId = Msg.ResShopList, ResponseType = typeof(ResShop), Idempotent = true },
        [Msg.ReqShopBuy] = new() { Service = "shop", Method = RpcMethod.ShopBuy, ResponseMsgId = Msg.ResShopBuy, ResponseType = typeof(ResShopBuy) },
        [Msg.ReqEquipStrengthen] = new() { Service = "base", Method = RpcMethod.EquipStrengthen, ResponseMsgId = Msg.ResEquipStrengthen, ResponseType = typeof(ResEquipStrengthen) },
        // 签到/首登/活动：P1 拆到独立 Activity 服务（7209）
        [Msg.ReqSignIn] = new() { Service = "activity", Method = RpcMethod.SignIn, ResponseMsgId = Msg.ResSignIn, ResponseType = typeof(ResSignIn) },
        [Msg.ReqDailyLogin] = new() { Service = "activity", Method = RpcMethod.DailyLogin, ResponseMsgId = Msg.ResDailyLogin, ResponseType = typeof(ResDailyLogin) },
        [Msg.ReqActivityList] = new() { Service = "activity", Method = RpcMethod.ActivityList, ResponseMsgId = Msg.ResActivityList, ResponseType = typeof(ResActivityList), Idempotent = true },

        // ---- Life（时装/坐骑/宠物/图鉴）----
        [Msg.ReqLifeInfo] = new() { Service = "life", Method = RpcMethod.LifeInfo, ResponseMsgId = Msg.ResLifeInfo, ResponseType = typeof(ResLife), Idempotent = true },
        [Msg.ReqLifeUnlock] = new() { Service = "life", Method = RpcMethod.LifeUnlock, ResponseMsgId = Msg.ResLifeUnlock, ResponseType = typeof(ResLife) },
        [Msg.ReqLifeEquip] = new() { Service = "life", Method = RpcMethod.LifeEquip, ResponseMsgId = Msg.ResLifeEquip, ResponseType = typeof(ResLife) },

        // ---- Battle（异步竞技场）----
        [Msg.ReqArenaInfo] = new() { Service = "battle", Method = RpcMethod.ArenaInfo, ResponseMsgId = Msg.ResArenaInfo, ResponseType = typeof(ResArena), Idempotent = true },
        [Msg.ReqArenaChallenge] = new() { Service = "battle", Method = RpcMethod.ArenaChallenge, ResponseMsgId = Msg.ResArenaChallenge, ResponseType = typeof(ResArenaResult) },

        // ---- Dungeon（副本）----
        [Msg.ReqDungeonList] = new() { Service = "dungeon", Method = RpcMethod.DungeonList, ResponseMsgId = Msg.ResDungeonList, ResponseType = typeof(ResDungeonList), Idempotent = true },
        [Msg.ReqDungeonEnter] = new() { Service = "dungeon", Method = RpcMethod.DungeonEnter, ResponseMsgId = Msg.ResDungeonEnter, ResponseType = typeof(ResDungeonEnter) },
        [Msg.ReqDungeonSettle] = new() { Service = "dungeon", Method = RpcMethod.DungeonSettle, ResponseMsgId = Msg.ResDungeonSettle, ResponseType = typeof(ResDungeonSettle) },

        // ---- Home（家园）----
        [Msg.ReqHomeInfo] = new() { Service = "home", Method = RpcMethod.HomeInfo, ResponseMsgId = Msg.ResHomeInfo, ResponseType = typeof(ResHome), Idempotent = true },
        [Msg.ReqHomePlace] = new() { Service = "home", Method = RpcMethod.HomePlace, ResponseMsgId = Msg.ResHomePlace, ResponseType = typeof(ResHome) },
        [Msg.ReqHomeVisit] = new() { Service = "home", Method = RpcMethod.HomeVisit, ResponseMsgId = Msg.ResHomeVisit, ResponseType = typeof(ResHomeVisit), Idempotent = true },

        // ---- 邮件 ----
        [Msg.ReqMailList]  = new() { Service = "trade", Method = RpcMethod.MailList,  ResponseMsgId = Msg.ResMailList,  ResponseType = typeof(ResMail), Idempotent = true },
        [Msg.ReqMailSend]  = new() { Service = "trade", Method = RpcMethod.MailSend,  ResponseMsgId = Msg.ResMailSend,  ResponseType = typeof(ResMail) },
        [Msg.ReqMailClaim] = new() { Service = "trade", Method = RpcMethod.MailClaim, ResponseMsgId = Msg.ResMailClaim, ResponseType = typeof(ResMail) },
        [Msg.ReqMailClaimAll] = new() { Service = "trade", Method = RpcMethod.MailClaimAll, ResponseMsgId = Msg.ResMailClaimAll, ResponseType = typeof(ResMail) },
    };

    /// <summary>
    /// 调试专用路由：只在 MMO_DEBUG=1 时存在。
    /// 生产环境不注册，客户端就算发这个号也只会得到 "unknown msg"。
    /// </summary>
    static GatewayService()
    {
        if (Environment.GetEnvironmentVariable("MMO_DEBUG") != "1") return;

        GatewayGlobalMap[Msg.ReqDebugGrantItem] = new GlobalRoute
        {
            Service = "base",
            Method = RpcMethod.AddItem,
            ResponseMsgId = Msg.ResDebugGrantItem,
            ResponseType = typeof(RpcAck),
        };
    }

    private async Task HandleGlobalAsync(Session session, uint msgId, IMessage msg, int timeoutMs = 3000)
    {
        if (!GatewayGlobalMap.TryGetValue(msgId, out var route)) return;

        // 连接级状态检查：这个属于网关（"你还没选角就不能交易"）
        if (session.State < SessionState.InBase)
        {
            SendError(session, msgId, ErrorCode.InvalidState);
            return;
        }

        long pid = session.PlayerId;
        long acc = session.AccountId;
        long epoch = session.SessionEpoch;
        string trace = Trace.Next();

        // 身份盖章：申请类请求里的 Name 由网关用**会话里的名字**填，服务端不信任客户端自报。
        switch (msg)
        {
            case ReqGuildJoin gj: gj.Name = session.Name; break;
            case ReqFriendAdd fa: fa.Name = session.Name; break;
        }

        try
        {
            string opId = RpcCodec.MakeOpId(pid, acc, trace);

            var resp = await RpcClient.For(route.Service)
                .CallAsync(route.Method, msg, timeoutMs: timeoutMs,
                           idempotent: route.Idempotent, opId: opId, traceId: trace, sessionEpoch: epoch)
                .ConfigureAwait(false);

            if (session.Conn.IsClosed || session.SessionEpoch != epoch || _sessions.GetByPlayer(pid) != session) return;
            if (resp.Code != 0)
            {
                Log.Warn($"[gateway] rpc {route.Service}/{route.Method} code={resp.Code} {resp.Error} trace={trace}");
                SendError(session, msgId, resp.Code);
                return;
            }

            // 响应原样回给客户端——网关不解释业务字段
            var typed = DecodeResponse(route.ResponseType, resp.Payload);
            Send(session, route.ResponseMsgId, typed);
        }
        catch (Exception ex)
        {
            Log.Error($"[gateway] 转发 {route.Service}/{route.Method} 异常 trace={trace}", ex);
            if (!session.Conn.IsClosed && session.SessionEpoch == epoch && _sessions.GetByPlayer(pid) == session)
                SendError(session, msgId, ErrorCode.SystemErr);
        }
    }

    private static IMessage DecodeResponse(Type type, byte[] payload)
    {
        // protobuf 会把"全默认值"的消息序列化成 0 字节，这里要返回默认实例
        if (payload == null || payload.Length == 0)
            return (IMessage)Activator.CreateInstance(type);

        try
        {
            using var ms = new System.IO.MemoryStream(payload);
            return (IMessage)ProtoBuf.Serializer.Deserialize(type, ms);
        }
        catch (Exception ex)
        {
            Log.Warn($"[gateway] 响应反序列化失败: {ex.Message}");
            return (IMessage)Activator.CreateInstance(type);
        }
    }

    private void SendError(Session session, uint reqMsgId, int code)
    {
        var route = GatewayGlobalMap[reqMsgId];
        var empty = (IMessage)Activator.CreateInstance(route.ResponseType);
        var status = route.ResponseType.GetProperty("Code");
        if (status == null) { session.Conn.Close(); return; }
        status.SetValue(empty, code);
        Send(session, route.ResponseMsgId, empty);
    }
}
