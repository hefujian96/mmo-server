using System;
using System.Collections.Generic;
using System.IO;
using ProtoBuf;
using ProtoBuf.Meta;
using Mmo.Shared.Messages;

namespace Mmo.Shared.Protocol;

public interface IMessageCodec
{
    /// <summary>把一条消息编码成整帧写入 dst，返回帧总长度；缓冲不足返回 -1。</summary>
    int Encode(uint msgId, ushort seq, Channel channel, IMessage body, Span<byte> dst);

    /// <summary>从帧头 + 载荷解出消息对象；未注册的消息返回 null。</summary>
    IMessage Decode(in FrameHeader header, ReadOnlySpan<byte> payload);
}

/// <summary>消息号 → 类型 的注册表。解码时必须靠它拿到具体类型。</summary>
public sealed class MessageRegistry
{
    private readonly Dictionary<uint, Type> _byId = new();

    public MessageRegistry Add(uint msgId, Type type)
    {
        _byId[msgId] = type;
        return this;
    }

    public Type Resolve(uint msgId) => _byId.TryGetValue(msgId, out var t) ? t : null;

    public int Count => _byId.Count;

    /// <summary>注册全部消息。</summary>
    public static MessageRegistry CreateDefault()
    {
        var r = new MessageRegistry();

        r.Add(Msg.ReqHeartbeat, typeof(ReqHeartbeat));
        r.Add(Msg.ResHeartbeat, typeof(ResHeartbeat));
        r.Add(Msg.ReqAuth, typeof(ReqAuth));
        r.Add(Msg.ResAuth, typeof(ResAuth));
        r.Add(Msg.NotifyKick, typeof(NotifyKick));
        r.Add(Msg.ResNotify, typeof(ResNotify));
        r.Add(Msg.ReqActivityList, typeof(ReqActivityList));
        r.Add(Msg.ResActivityList, typeof(ResActivityList));
        r.Add(Msg.ReqLifeInfo, typeof(ReqLifeInfo));
        r.Add(Msg.ResLifeInfo, typeof(ResLife));
        r.Add(Msg.ReqLifeUnlock, typeof(ReqLifeUnlock));
        r.Add(Msg.ResLifeUnlock, typeof(ResLife));
        r.Add(Msg.ReqLifeEquip, typeof(ReqLifeEquip));
        r.Add(Msg.ResLifeEquip, typeof(ResLife));
        r.Add(Msg.ReqArenaInfo, typeof(ReqArenaInfo));
        r.Add(Msg.ResArenaInfo, typeof(ResArena));
        r.Add(Msg.ReqArenaChallenge, typeof(ReqArenaChallenge));
        r.Add(Msg.ResArenaChallenge, typeof(ResArenaResult));
        r.Add(Msg.ReqDungeonList, typeof(ReqDungeonList));
        r.Add(Msg.ResDungeonList, typeof(ResDungeonList));
        r.Add(Msg.ReqDungeonEnter, typeof(ReqDungeonEnter));
        r.Add(Msg.ResDungeonEnter, typeof(ResDungeonEnter));
        r.Add(Msg.ReqDungeonSettle, typeof(ReqDungeonSettle));
        r.Add(Msg.ResDungeonSettle, typeof(ResDungeonSettle));
        r.Add(Msg.ReqHomeInfo, typeof(ReqHomeInfo));
        r.Add(Msg.ResHomeInfo, typeof(ResHome));
        r.Add(Msg.ReqHomePlace, typeof(ReqHomePlace));
        r.Add(Msg.ResHomePlace, typeof(ResHome));
        r.Add(Msg.ReqHomeVisit, typeof(ReqHomeVisit));
        r.Add(Msg.ResHomeVisit, typeof(ResHomeVisit));
        r.Add(Msg.ReqDebugGrantItem, typeof(RpcAddItemReq));
        r.Add(Msg.ResDebugGrantItem, typeof(RpcAck));

        r.Add(Msg.ReqPlayerList, typeof(ReqPlayerList));
        r.Add(Msg.ResPlayerList, typeof(ResPlayerList));
        r.Add(Msg.ReqSelectPlayer, typeof(ReqSelectPlayer));
        r.Add(Msg.ResSelectPlayer, typeof(ResSelectPlayer));
        r.Add(Msg.ReqEnterScene, typeof(ReqEnterScene));
        r.Add(Msg.ResEnterScene, typeof(ResEnterScene));
        r.Add(Msg.ResPlayerVitals, typeof(ResPlayerVitals));

        r.Add(Msg.ReqMoveTo, typeof(ReqMoveTo));
        r.Add(Msg.ResMoveTo, typeof(ResMoveTo));
        r.Add(Msg.ResSyncStatus, typeof(ResSyncStatus));
        r.Add(Msg.ResEnterAOI, typeof(ResEnterAOI));
        r.Add(Msg.ResLeaveAOI, typeof(ResLeaveAOI));
        r.Add(Msg.ResEntityEnter, typeof(ResEntityEnter));
        r.Add(Msg.ResEntityLeave, typeof(ResEntityLeave));
        r.Add(Msg.ResEntityStates, typeof(ResEntityStates));

        // ---- 战斗 ----
        r.Add(Msg.ResExpGain, typeof(ResExpGain));
        r.Add(Msg.ReqAttack, typeof(ReqAttack));
        r.Add(Msg.ReqPickup, typeof(ReqPickup));
        r.Add(Msg.ResPickup, typeof(ResPickup));
        r.Add(Msg.ResMonsterState, typeof(ResMonsterState));
        r.Add(Msg.ResDropSpawn, typeof(ResDropSpawn));

        r.Add(Msg.ReqCast, typeof(ReqCast));
        r.Add(Msg.ResCast, typeof(ResCast));
        r.Add(Msg.ResCastStart, typeof(ResCastStart));
        r.Add(Msg.ResCastInterrupt, typeof(ResCastInterrupt));
        r.Add(Msg.ResDamage, typeof(ResDamage));
        r.Add(Msg.ResHeal, typeof(ResHeal));
        r.Add(Msg.ResAuraChange, typeof(ResAuraChange));
        r.Add(Msg.ResDeath, typeof(ResDeath));
        r.Add(Msg.ResRevive, typeof(ResRevive));
        r.Add(Msg.ResCombatBatch, typeof(ResCombatBatch));

        // ---- 物品 ----
        r.Add(Msg.ReqPullBackpack, typeof(ReqPullBackpack));
        r.Add(Msg.ResBackpack, typeof(ResBackpack));
        r.Add(Msg.ReqEquip, typeof(ReqEquip));
        r.Add(Msg.ResEquip, typeof(ResEquip));
        r.Add(Msg.ReqUnequip, typeof(ReqUnequip));
        r.Add(Msg.ResUnequip, typeof(ResUnequip));
        r.Add(Msg.ReqDestroyItem, typeof(ReqDestroyItem));
        r.Add(Msg.ResDestroyItem, typeof(ResDestroyItem));
        r.Add(Msg.ResItemChanged, typeof(ResItemChanged));
        r.Add(Msg.ReqShopList, typeof(ReqShopList));
        r.Add(Msg.ResShopList, typeof(ResShop));
        r.Add(Msg.ReqShopBuy, typeof(ReqShopBuy));
        r.Add(Msg.ResShopBuy, typeof(ResShopBuy));
        r.Add(Msg.ReqEquipStrengthen, typeof(ReqEquipStrengthen));
        r.Add(Msg.ResEquipStrengthen, typeof(ResEquipStrengthen));

        // ---- 全局 ----
        r.Add(Msg.ReqChatSend, typeof(ReqChatSend));
        r.Add(Msg.ResChatSend, typeof(ResChatSend));
        r.Add(Msg.ReqChatHistory, typeof(ReqChatHistory));
        r.Add(Msg.ResChatHistory, typeof(ResChatHistory));
        r.Add(Msg.ResChatMessage, typeof(ResChatMessage));
        r.Add(Msg.ResChatBatch, typeof(ResChatBatch));
        r.Add(Msg.ReqChatBlock, typeof(ReqChatBlock));
        r.Add(Msg.ResChatBlock, typeof(ResChatBlock));
        r.Add(Msg.ReqChatBlockList, typeof(ReqChatBlockList));
        r.Add(Msg.ResChatBlockList, typeof(ResChatBlockList));

        r.Add(Msg.ReqPlayerProfile, typeof(ReqPlayerProfile));
        r.Add(Msg.ResPlayerProfile, typeof(ResPlayerProfile));
        r.Add(Msg.ReqSignIn, typeof(ReqSignIn));
        r.Add(Msg.ResSignIn, typeof(ResSignIn));
        r.Add(Msg.ReqDailyLogin, typeof(ReqDailyLogin));
        r.Add(Msg.ResDailyLogin, typeof(ResDailyLogin));

        r.Add(Msg.ReqFriendAdd, typeof(ReqFriendAdd));
        r.Add(Msg.ResFriendAdd, typeof(ResFriend));
        r.Add(Msg.ReqFriendRemove, typeof(ReqFriendRemove));
        r.Add(Msg.ResFriendRemove, typeof(ResFriend));
        r.Add(Msg.ReqFriendList, typeof(ReqFriendList));
        r.Add(Msg.ResFriendList, typeof(ResFriend));
        r.Add(Msg.ReqFriendApprove, typeof(ReqFriendApprove));
        r.Add(Msg.ResFriendApprove, typeof(ResFriend));
        r.Add(Msg.ReqFriendApplyList, typeof(ReqFriendApplyList));
        r.Add(Msg.ResFriendApplyList, typeof(ResFriendApplies));
        r.Add(Msg.ReqFriendRemark, typeof(ReqFriendRemark));
        r.Add(Msg.ResFriendRemark, typeof(ResFriend));
        r.Add(Msg.ReqFriendBlock, typeof(ReqFriendBlock));
        r.Add(Msg.ResFriendBlock, typeof(ResFriend));
        r.Add(Msg.ReqFriendBlockList, typeof(ReqFriendBlockList));
        r.Add(Msg.ResFriendBlockList, typeof(ResSocialBlocks));

        r.Add(Msg.ReqGuildCreate, typeof(ReqGuildCreate));
        r.Add(Msg.ResGuildCreate, typeof(ResGuild));
        r.Add(Msg.ReqGuildJoin, typeof(ReqGuildJoin));
        r.Add(Msg.ResGuildJoin, typeof(ResGuild));
        r.Add(Msg.ReqGuildLeave, typeof(ReqGuildLeave));
        r.Add(Msg.ResGuildLeave, typeof(ResGuild));
        r.Add(Msg.ReqGuildInfo, typeof(ReqGuildInfo));
        r.Add(Msg.ResGuildInfo, typeof(ResGuild));
        r.Add(Msg.ReqGuildApprove, typeof(ReqGuildApprove));
        r.Add(Msg.ResGuildApprove, typeof(ResGuild));
        r.Add(Msg.ReqGuildApplyList, typeof(ReqGuildApplyList));
        r.Add(Msg.ResGuildApplyList, typeof(ResGuildApplies));
        r.Add(Msg.ReqGuildKick, typeof(ReqGuildKick));
        r.Add(Msg.ResGuildKick, typeof(ResGuild));
        r.Add(Msg.ReqGuildSetPosition, typeof(ReqGuildSetPosition));
        r.Add(Msg.ResGuildSetPosition, typeof(ResGuild));
        r.Add(Msg.ReqGuildSetNotice, typeof(ReqGuildSetNotice));
        r.Add(Msg.ResGuildSetNotice, typeof(ResGuild));

        r.Add(Msg.ReqTeamCreate, typeof(ReqTeamCreate));
        r.Add(Msg.ResTeamCreate, typeof(ResTeam));
        r.Add(Msg.ReqTeamInvite, typeof(ReqTeamInvite));
        r.Add(Msg.ResTeamInvite, typeof(ResTeam));
        r.Add(Msg.ReqTeamLeave, typeof(ReqTeamLeave));
        r.Add(Msg.ResTeamLeave, typeof(ResTeam));
        r.Add(Msg.ReqTeamKick, typeof(ReqTeamKick));
        r.Add(Msg.ResTeamKick, typeof(ResTeam));
        r.Add(Msg.ReqTeamInfo, typeof(ReqTeamInfo));
        r.Add(Msg.ResTeamInfo, typeof(ResTeam));
        r.Add(Msg.ReqTeamSetLeader, typeof(ReqTeamSetLeader));
        r.Add(Msg.ResTeamSetLeader, typeof(ResTeam));

        r.Add(Msg.ReqMailList, typeof(ReqMailList));
        r.Add(Msg.ResMailList, typeof(ResMail));
        r.Add(Msg.ReqMailSend, typeof(ReqMailSend));
        r.Add(Msg.ResMailSend, typeof(ResMail));
        r.Add(Msg.ReqMailClaim, typeof(ReqMailClaim));
        r.Add(Msg.ResMailClaim, typeof(ResMail));
        r.Add(Msg.ReqMailClaimAll, typeof(ReqMailClaimAll));
        r.Add(Msg.ResMailClaimAll, typeof(ResMail));

        r.Add(Msg.ReqAuctionList, typeof(ReqAuctionList));
        r.Add(Msg.ResAuctionList, typeof(ResAuction));
        r.Add(Msg.ReqAuctionSell, typeof(ReqAuctionSell));
        r.Add(Msg.ResAuctionSell, typeof(ResAuction));
        r.Add(Msg.ReqAuctionBuy, typeof(ReqAuctionBuy));
        r.Add(Msg.ResAuctionBuy, typeof(ResAuction));
        r.Add(Msg.ReqAuctionCancel, typeof(ReqAuctionCancel));
        r.Add(Msg.ReqAuctionBid, typeof(ReqAuctionBid));
        r.Add(Msg.ResAuctionBid, typeof(ResAuctionBid));
        r.Add(Msg.ResAuctionCancel, typeof(ResAuction));

        r.Add(Msg.ReqRankTop, typeof(ReqRankTop));
        r.Add(Msg.ResRankTop, typeof(ResRank));
        r.Add(Msg.ReqRankMyRank, typeof(ReqRankMyRank));
        r.Add(Msg.ResRankMyRank, typeof(ResRankMyRank));

        return r;
    }
}

/// <summary>
/// protobuf-net 编解码实现。
/// <para>
/// 备注：设计文档里接口签名是 <c>Encode(in FrameHeader, ...)</c>，
/// 但帧头里的 Length 依赖载荷长度，所以改成由编解码器自己拼头。
/// </para>
/// </summary>
public sealed class ProtobufNetCodec : IMessageCodec
{
    private readonly MessageRegistry _registry;

    // 单线程复用缓冲。编码/解码不会嵌套，所以安全。
    [ThreadStatic] private static MemoryStream _ms;

    public ProtobufNetCodec(MessageRegistry registry)
    {
        _registry = registry;
    }

    public int Encode(uint msgId, ushort seq, Channel channel, IMessage body, Span<byte> dst)
    {
        var ms = _ms ??= new MemoryStream(1024);
        ms.Position = 0;
        ms.SetLength(0);

        if (body != null)
            RuntimeTypeModel.Default.Serialize(ms, body);

        int payloadLen = (int)ms.Length;
        int total = FrameHeader.Size + payloadLen;
        if (total > dst.Length) return -1;

        var header = new FrameHeader(
            (uint)total, msgId, seq, FrameHeader.CurrentVersion,
            (byte)channel, (byte)FrameFlags.None, 0);
        header.WriteTo(dst);

        if (payloadLen > 0)
            ms.GetBuffer().AsSpan(0, payloadLen).CopyTo(dst[FrameHeader.Size..]);

        return total;
    }

    public IMessage Decode(in FrameHeader header, ReadOnlySpan<byte> payload)
    {
        var type = _registry.Resolve(header.MsgId);
        if (type == null) return null;

        if (payload.Length == 0)
            return (IMessage)Activator.CreateInstance(type);

        var ms = _ms ??= new MemoryStream(1024);
        ms.Position = 0;
        ms.SetLength(0);
#if NET8_0_OR_GREATER
        ms.Write(payload);
#else
        var arr = payload.ToArray();
        ms.Write(arr, 0, arr.Length);
#endif
        ms.Position = 0;

        return (IMessage)RuntimeTypeModel.Default.Deserialize(ms, null, type);
    }
}
