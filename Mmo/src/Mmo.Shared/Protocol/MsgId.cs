namespace Mmo.Shared.Protocol;

/// <summary>
/// 模块号。分配规则：历史段不复用；每个模块命令号独立编号。
/// </summary>
public enum Module : ushort
{
    System = 1,
    Auth = 101,
    Player = 102,
    Scene = 103,
    Fight = 104,   // M2
    Item = 105,    // M3
    Chat = 106,    // M4
    Social = 107,  // M4
    Mail = 108,    // M4
    Trade = 109,   // M4
    Activity = 110,// M5
    Rank = 111,    // M4
    Dungeon = 112, // M4
    Life = 113,    // P1
    Battle = 114,  // P2
    Home = 115,    // P2
}

public static class MsgId
{
    public static uint Make(Module module, ushort cmd) => ((uint)module << 16) | cmd;
    public static Module GetModule(uint msgId) => (Module)(msgId >> 16);
    public static ushort GetCmd(uint msgId) => (ushort)(msgId & 0xFFFF);
}

/// <summary>System 模块命令号。</summary>
public static class SystemCmd
{
    public const ushort ReqHeartbeat = 1;
    public const ushort ResHeartbeat = 2;
    public const ushort ReqAuth = 3;
    public const ushort ResAuth = 4;
    public const ushort NotifyKick = 5;
    public const ushort ResNotify = 6;   // P1：通用服务端通知（走 Chat 推送总线）

    /// <summary>仅调试模式开放：给当前玩家注入一件物品（压测/端到端测试用）。</summary>
    public const ushort ReqDebugGrantItem = 90;
    public const ushort ResDebugGrantItem = 91;
}

/// <summary>Player 模块命令号。</summary>
public static class PlayerCmd
{
    public const ushort ReqPlayerList = 100;
    public const ushort ResPlayerList = 101;
    public const ushort ReqSelectPlayer = 102;
    public const ushort ResSelectPlayer = 103;
    public const ushort ReqEnterScene = 104;
    public const ushort ResEnterScene = 105;
    public const ushort ResPlayerVitals = 106;
    public const ushort ResExpGain = 107;
    public const ushort ReqPlayerProfile = 108;   // 点名字看资料
    public const ushort ResPlayerProfile = 109;

    // P0：签到 / 每日首登
    public const ushort ReqSignIn = 110;
    public const ushort ResSignIn = 111;
    public const ushort ReqDailyLogin = 112;
    public const ushort ResDailyLogin = 113;
}

/// <summary>Scene 模块命令号。</summary>
public static class SceneCmd
{
    public const ushort ReqMoveTo = 100;
    public const ushort ResMoveTo = 101;
    public const ushort ResSyncStatus = 102;
    public const ushort ResEnterAOI = 104;
    public const ushort ResLeaveAOI = 106;
    public const ushort ResEntityEnter = 108;
    public const ushort ResEntityLeave = 110;
    public const ushort ResEntitySync = 112;

    // ---- 战斗 ----
    public const ushort ReqAttack = 120;        // 普攻（无读条）
    public const ushort ReqPickup = 122;
    public const ushort ResPickup = 123;
    public const ushort ResMonsterState = 124;  // 怪物状态同步（5Hz）
    public const ushort ResDropSpawn = 126;     // 掉落物出现
    public const ushort ResEntityStates = 128;  // 按玩家聚合的状态包（100ms）
}

/// <summary>Home 模块命令号。</summary>
public static class HomeCmd
{
    public const ushort ReqHomeInfo = 100;
    public const ushort ResHomeInfo = 101;
    public const ushort ReqHomePlace = 102;
    public const ushort ResHomePlace = 103;
    public const ushort ReqHomeVisit = 104;
    public const ushort ResHomeVisit = 105;
}

/// <summary>Dungeon 模块命令号。</summary>
public static class DungeonCmd
{
    public const ushort ReqDungeonList = 100;
    public const ushort ResDungeonList = 101;
    public const ushort ReqDungeonEnter = 102;
    public const ushort ResDungeonEnter = 103;
    public const ushort ReqDungeonSettle = 104;
    public const ushort ResDungeonSettle = 105;
}

/// <summary>Battle 模块命令号。</summary>
public static class BattleCmd
{
    public const ushort ReqArenaInfo = 100;
    public const ushort ResArenaInfo = 101;
    public const ushort ReqArenaChallenge = 102;
    public const ushort ResArenaChallenge = 103;
}

/// <summary>Life 模块命令号。</summary>
public static class LifeCmd
{
    public const ushort ReqLifeInfo = 100;
    public const ushort ResLifeInfo = 101;
    public const ushort ReqLifeUnlock = 102;
    public const ushort ResLifeUnlock = 103;
    public const ushort ReqLifeEquip = 104;
    public const ushort ResLifeEquip = 105;
}

/// <summary>Activity 模块命令号。</summary>
public static class ActivityCmd
{
    public const ushort ReqActivityList = 100;
    public const ushort ResActivityList = 101;
}

/// <summary>全局服务命令号。</summary>
public static class GlobalCmd
{
    // Chat
    public const ushort ReqChatSend = 100;
    public const ushort ResChatSend = 101;
    public const ushort ReqChatHistory = 102;
    public const ushort ResChatHistory = 103;
    public const ushort ResChatMessage = 104;   // 实时推送（服务端 → 客户端）
    public const ushort ResChatBatch = 105;     // 批量推送（预留）
    public const ushort ReqChatBlock = 106;     // 拉黑/解除
    public const ushort ResChatBlock = 107;
    public const ushort ReqChatBlockList = 108; // 查自己的黑名单
    public const ushort ResChatBlockList = 109;

    // Social：好友 100~199，公会 200~299
    public const ushort ReqFriendAdd = 100;
    public const ushort ResFriendAdd = 101;
    public const ushort ReqFriendRemove = 102;
    public const ushort ResFriendRemove = 103;
    public const ushort ReqFriendList = 104;
    public const ushort ResFriendList = 105;
    public const ushort ReqFriendApprove = 106;
    public const ushort ResFriendApprove = 107;
    public const ushort ReqFriendApplyList = 108;
    public const ushort ResFriendApplyList = 109;
    public const ushort ReqFriendRemark = 110;
    public const ushort ResFriendRemark = 111;
    public const ushort ReqFriendBlock = 112;
    public const ushort ResFriendBlock = 113;
    public const ushort ReqFriendBlockList = 114;
    public const ushort ResFriendBlockList = 115;

    public const ushort ReqGuildCreate = 200;
    public const ushort ResGuildCreate = 201;
    public const ushort ReqGuildJoin = 202;
    public const ushort ResGuildJoin = 203;
    public const ushort ReqGuildLeave = 204;
    public const ushort ResGuildLeave = 205;
    public const ushort ReqGuildInfo = 206;
    public const ushort ResGuildInfo = 207;
    public const ushort ReqGuildApprove = 208;
    public const ushort ResGuildApprove = 209;
    public const ushort ReqGuildApplyList = 210;
    public const ushort ResGuildApplyList = 211;
    public const ushort ReqGuildKick = 212;
    public const ushort ResGuildKick = 213;
    public const ushort ReqGuildSetPosition = 214;
    public const ushort ResGuildSetPosition = 215;
    public const ushort ReqGuildSetNotice = 216;
    public const ushort ResGuildSetNotice = 217;

    // 队伍（Social 模块 300~319）
    public const ushort ReqTeamCreate = 300;
    public const ushort ResTeamCreate = 301;
    public const ushort ReqTeamInvite = 302;
    public const ushort ResTeamInvite = 303;
    public const ushort ReqTeamLeave = 304;
    public const ushort ResTeamLeave = 305;
    public const ushort ReqTeamKick = 306;
    public const ushort ResTeamKick = 307;
    public const ushort ReqTeamInfo = 308;
    public const ushort ResTeamInfo = 309;
    public const ushort ReqTeamSetLeader = 310;
    public const ushort ResTeamSetLeader = 311;

    // Mail
    public const ushort ReqMailList = 100;
    public const ushort ResMailList = 101;
    public const ushort ReqMailSend = 104;
    public const ushort ResMailSend = 105;
    public const ushort ReqMailClaim = 102;
    public const ushort ResMailClaim = 103;
    public const ushort ReqMailClaimAll = 106;
    public const ushort ResMailClaimAll = 107;

    // Trade（拍卖）
    public const ushort ReqAuctionList = 100;
    public const ushort ResAuctionList = 101;
    public const ushort ReqAuctionSell = 102;
    public const ushort ResAuctionSell = 103;
    public const ushort ReqAuctionBuy = 104;
    public const ushort ResAuctionBuy = 105;
    public const ushort ReqAuctionCancel = 106;
    public const ushort ReqAuctionBid = 108;
    public const ushort ResAuctionBid = 109;
    public const ushort ResAuctionCancel = 107;

    // Rank
    public const ushort ReqRankTop = 100;
    public const ushort ResRankTop = 101;
    public const ushort ReqRankMyRank = 102;
    public const ushort ResRankMyRank = 103;
}

/// <summary>Item 模块命令号。</summary>
public static class ItemCmd
{
    public const ushort ReqPullBackpack = 100;
    public const ushort ResBackpack = 101;
    public const ushort ReqEquip = 102;
    public const ushort ResEquip = 103;
    public const ushort ReqUnequip = 104;
    public const ushort ResUnequip = 105;
    public const ushort ReqDestroyItem = 106;
    public const ushort ResDestroyItem = 107;
    public const ushort ResItemChanged = 110;

    // P0：商店 / 强化
    public const ushort ReqShopList = 120;
    public const ushort ResShopList = 121;
    public const ushort ReqShopBuy = 122;
    public const ushort ResShopBuy = 123;
    public const ushort ReqEquipStrengthen = 124;
    public const ushort ResEquipStrengthen = 125;
}

/// <summary>Fight 模块命令号。</summary>
public static class FightCmd
{
    public const ushort ReqCast = 100;
    public const ushort ResCast = 101;
    public const ushort ResCastStart = 102;     // 读条开始（广播）
    public const ushort ResCastInterrupt = 103; // 读条被打断（广播）
    public const ushort ResDamage = 104;        // 伤害数字（广播）
    public const ushort ResHeal = 105;
    public const ushort ResAuraChange = 106;    // Buff 增删改
    public const ushort ResDeath = 108;
    public const ushort ResRevive = 110;

    /// <summary>战斗表现批量包（同一观察者、同一窗口内的伤害/治疗/读条合并）。</summary>
    public const ushort ResCombatBatch = 112;
}

/// <summary>常用消息号的便捷常量。</summary>
public static class Msg
{
    /// <summary>RPC 信封保留号（不走模块表）。</summary>
    public const uint RpcEnvelopeId = 0x00FF0001;

    public static readonly uint ReqHeartbeat = MsgId.Make(Module.System, SystemCmd.ReqHeartbeat);
    public static readonly uint ResHeartbeat = MsgId.Make(Module.System, SystemCmd.ResHeartbeat);
    public static readonly uint ReqAuth = MsgId.Make(Module.System, SystemCmd.ReqAuth);
    public static readonly uint ResAuth = MsgId.Make(Module.System, SystemCmd.ResAuth);
    public static readonly uint NotifyKick = MsgId.Make(Module.System, SystemCmd.NotifyKick);
    public static readonly uint ResNotify = MsgId.Make(Module.System, SystemCmd.ResNotify);
    public static readonly uint ReqDebugGrantItem = MsgId.Make(Module.System, SystemCmd.ReqDebugGrantItem);
    public static readonly uint ResDebugGrantItem = MsgId.Make(Module.System, SystemCmd.ResDebugGrantItem);

    /// <summary>
    /// 高频状态同步包：允许在拥塞时丢弃/降频（丢了下次同步会补上）。
    /// <para>网关的发送队列分级、场景的背压降频都以它为唯一判据。</para>
    /// </summary>
    public static bool IsDiscardableDownlink(uint msgId) =>
        msgId == ResMonsterState
        || msgId == ResEntityEnter
        || msgId == ResEntityLeave
        || msgId == ResSyncStatus
        || msgId == ResMoveTo
        || msgId == ResEntityStates
        // 战斗表现包也是"下一包自愈"的：HP 由实体状态包承载，
        // 伤害数字丢了只影响观感，不该因为拥塞去挤掉交易/死亡这类关键消息。
        || msgId == ResCombatBatch;

    public static readonly uint ReqPlayerList = MsgId.Make(Module.Player, PlayerCmd.ReqPlayerList);
    public static readonly uint ResPlayerList = MsgId.Make(Module.Player, PlayerCmd.ResPlayerList);
    public static readonly uint ReqSelectPlayer = MsgId.Make(Module.Player, PlayerCmd.ReqSelectPlayer);
    public static readonly uint ResSelectPlayer = MsgId.Make(Module.Player, PlayerCmd.ResSelectPlayer);
    public static readonly uint ReqEnterScene = MsgId.Make(Module.Player, PlayerCmd.ReqEnterScene);
    public static readonly uint ResEnterScene = MsgId.Make(Module.Player, PlayerCmd.ResEnterScene);
    public static readonly uint ResPlayerVitals = MsgId.Make(Module.Player, PlayerCmd.ResPlayerVitals);
    public static readonly uint ResExpGain = MsgId.Make(Module.Player, PlayerCmd.ResExpGain);
    public static readonly uint ReqPlayerProfile = MsgId.Make(Module.Player, PlayerCmd.ReqPlayerProfile);
    public static readonly uint ResPlayerProfile = MsgId.Make(Module.Player, PlayerCmd.ResPlayerProfile);
    public static readonly uint ReqSignIn = MsgId.Make(Module.Player, PlayerCmd.ReqSignIn);
    public static readonly uint ResSignIn = MsgId.Make(Module.Player, PlayerCmd.ResSignIn);
    public static readonly uint ReqDailyLogin = MsgId.Make(Module.Player, PlayerCmd.ReqDailyLogin);
    public static readonly uint ResDailyLogin = MsgId.Make(Module.Player, PlayerCmd.ResDailyLogin);

    public static readonly uint ReqMoveTo = MsgId.Make(Module.Scene, SceneCmd.ReqMoveTo);
    public static readonly uint ResMoveTo = MsgId.Make(Module.Scene, SceneCmd.ResMoveTo);
    public static readonly uint ResSyncStatus = MsgId.Make(Module.Scene, SceneCmd.ResSyncStatus);
    public static readonly uint ResEnterAOI = MsgId.Make(Module.Scene, SceneCmd.ResEnterAOI);
    public static readonly uint ResLeaveAOI = MsgId.Make(Module.Scene, SceneCmd.ResLeaveAOI);
    public static readonly uint ResEntityEnter = MsgId.Make(Module.Scene, SceneCmd.ResEntityEnter);
    public static readonly uint ResEntityLeave = MsgId.Make(Module.Scene, SceneCmd.ResEntityLeave);
    public static readonly uint ResEntitySync = MsgId.Make(Module.Scene, SceneCmd.ResEntitySync);
    public static readonly uint ReqAttack = MsgId.Make(Module.Scene, SceneCmd.ReqAttack);
    public static readonly uint ReqPickup = MsgId.Make(Module.Scene, SceneCmd.ReqPickup);
    public static readonly uint ResPickup = MsgId.Make(Module.Scene, SceneCmd.ResPickup);
    public static readonly uint ResMonsterState = MsgId.Make(Module.Scene, SceneCmd.ResMonsterState);
    public static readonly uint ResDropSpawn = MsgId.Make(Module.Scene, SceneCmd.ResDropSpawn);
    public static readonly uint ResEntityStates = MsgId.Make(Module.Scene, SceneCmd.ResEntityStates);

    // ---- 全局 ----
    public static readonly uint ReqChatSend = MsgId.Make(Module.Chat, GlobalCmd.ReqChatSend);
    public static readonly uint ResChatSend = MsgId.Make(Module.Chat, GlobalCmd.ResChatSend);
    public static readonly uint ReqChatHistory = MsgId.Make(Module.Chat, GlobalCmd.ReqChatHistory);
    public static readonly uint ResChatHistory = MsgId.Make(Module.Chat, GlobalCmd.ResChatHistory);
    public static readonly uint ResChatMessage = MsgId.Make(Module.Chat, GlobalCmd.ResChatMessage);
    public static readonly uint ResChatBatch = MsgId.Make(Module.Chat, GlobalCmd.ResChatBatch);
    public static readonly uint ReqChatBlock = MsgId.Make(Module.Chat, GlobalCmd.ReqChatBlock);
    public static readonly uint ResChatBlock = MsgId.Make(Module.Chat, GlobalCmd.ResChatBlock);
    public static readonly uint ReqChatBlockList = MsgId.Make(Module.Chat, GlobalCmd.ReqChatBlockList);
    public static readonly uint ResChatBlockList = MsgId.Make(Module.Chat, GlobalCmd.ResChatBlockList);

    public static readonly uint ReqFriendAdd = MsgId.Make(Module.Social, GlobalCmd.ReqFriendAdd);
    public static readonly uint ResFriendAdd = MsgId.Make(Module.Social, GlobalCmd.ResFriendAdd);
    public static readonly uint ReqFriendRemove = MsgId.Make(Module.Social, GlobalCmd.ReqFriendRemove);
    public static readonly uint ResFriendRemove = MsgId.Make(Module.Social, GlobalCmd.ResFriendRemove);
    public static readonly uint ReqFriendList = MsgId.Make(Module.Social, GlobalCmd.ReqFriendList);
    public static readonly uint ResFriendList = MsgId.Make(Module.Social, GlobalCmd.ResFriendList);
    public static readonly uint ReqFriendApprove = MsgId.Make(Module.Social, GlobalCmd.ReqFriendApprove);
    public static readonly uint ResFriendApprove = MsgId.Make(Module.Social, GlobalCmd.ResFriendApprove);
    public static readonly uint ReqFriendApplyList = MsgId.Make(Module.Social, GlobalCmd.ReqFriendApplyList);
    public static readonly uint ResFriendApplyList = MsgId.Make(Module.Social, GlobalCmd.ResFriendApplyList);
    public static readonly uint ReqFriendRemark = MsgId.Make(Module.Social, GlobalCmd.ReqFriendRemark);
    public static readonly uint ResFriendRemark = MsgId.Make(Module.Social, GlobalCmd.ResFriendRemark);
    public static readonly uint ReqFriendBlock = MsgId.Make(Module.Social, GlobalCmd.ReqFriendBlock);
    public static readonly uint ResFriendBlock = MsgId.Make(Module.Social, GlobalCmd.ResFriendBlock);
    public static readonly uint ReqFriendBlockList = MsgId.Make(Module.Social, GlobalCmd.ReqFriendBlockList);
    public static readonly uint ResFriendBlockList = MsgId.Make(Module.Social, GlobalCmd.ResFriendBlockList);

    public static readonly uint ReqGuildCreate = MsgId.Make(Module.Social, GlobalCmd.ReqGuildCreate);
    public static readonly uint ResGuildCreate = MsgId.Make(Module.Social, GlobalCmd.ResGuildCreate);
    public static readonly uint ReqGuildJoin = MsgId.Make(Module.Social, GlobalCmd.ReqGuildJoin);
    public static readonly uint ResGuildJoin = MsgId.Make(Module.Social, GlobalCmd.ResGuildJoin);
    public static readonly uint ReqGuildLeave = MsgId.Make(Module.Social, GlobalCmd.ReqGuildLeave);
    public static readonly uint ResGuildLeave = MsgId.Make(Module.Social, GlobalCmd.ResGuildLeave);
    public static readonly uint ReqGuildInfo = MsgId.Make(Module.Social, GlobalCmd.ReqGuildInfo);
    public static readonly uint ResGuildInfo = MsgId.Make(Module.Social, GlobalCmd.ResGuildInfo);
    public static readonly uint ReqGuildApprove = MsgId.Make(Module.Social, GlobalCmd.ReqGuildApprove);
    public static readonly uint ResGuildApprove = MsgId.Make(Module.Social, GlobalCmd.ResGuildApprove);
    public static readonly uint ReqGuildApplyList = MsgId.Make(Module.Social, GlobalCmd.ReqGuildApplyList);
    public static readonly uint ResGuildApplyList = MsgId.Make(Module.Social, GlobalCmd.ResGuildApplyList);
    public static readonly uint ReqGuildKick = MsgId.Make(Module.Social, GlobalCmd.ReqGuildKick);
    public static readonly uint ResGuildKick = MsgId.Make(Module.Social, GlobalCmd.ResGuildKick);
    public static readonly uint ReqGuildSetPosition = MsgId.Make(Module.Social, GlobalCmd.ReqGuildSetPosition);
    public static readonly uint ResGuildSetPosition = MsgId.Make(Module.Social, GlobalCmd.ResGuildSetPosition);
    public static readonly uint ReqGuildSetNotice = MsgId.Make(Module.Social, GlobalCmd.ReqGuildSetNotice);
    public static readonly uint ResGuildSetNotice = MsgId.Make(Module.Social, GlobalCmd.ResGuildSetNotice);

    public static readonly uint ReqTeamCreate = MsgId.Make(Module.Social, GlobalCmd.ReqTeamCreate);
    public static readonly uint ResTeamCreate = MsgId.Make(Module.Social, GlobalCmd.ResTeamCreate);
    public static readonly uint ReqTeamInvite = MsgId.Make(Module.Social, GlobalCmd.ReqTeamInvite);
    public static readonly uint ResTeamInvite = MsgId.Make(Module.Social, GlobalCmd.ResTeamInvite);
    public static readonly uint ReqTeamLeave = MsgId.Make(Module.Social, GlobalCmd.ReqTeamLeave);
    public static readonly uint ResTeamLeave = MsgId.Make(Module.Social, GlobalCmd.ResTeamLeave);
    public static readonly uint ReqTeamKick = MsgId.Make(Module.Social, GlobalCmd.ReqTeamKick);
    public static readonly uint ResTeamKick = MsgId.Make(Module.Social, GlobalCmd.ResTeamKick);
    public static readonly uint ReqTeamInfo = MsgId.Make(Module.Social, GlobalCmd.ReqTeamInfo);
    public static readonly uint ResTeamInfo = MsgId.Make(Module.Social, GlobalCmd.ResTeamInfo);
    public static readonly uint ReqTeamSetLeader = MsgId.Make(Module.Social, GlobalCmd.ReqTeamSetLeader);
    public static readonly uint ResTeamSetLeader = MsgId.Make(Module.Social, GlobalCmd.ResTeamSetLeader);

    public static readonly uint ReqMailList = MsgId.Make(Module.Mail, GlobalCmd.ReqMailList);
    public static readonly uint ResMailList = MsgId.Make(Module.Mail, GlobalCmd.ResMailList);
    public static readonly uint ReqMailSend = MsgId.Make(Module.Mail, GlobalCmd.ReqMailSend);
    public static readonly uint ResMailSend = MsgId.Make(Module.Mail, GlobalCmd.ResMailSend);
    public static readonly uint ReqMailClaim = MsgId.Make(Module.Mail, GlobalCmd.ReqMailClaim);
    public static readonly uint ResMailClaim = MsgId.Make(Module.Mail, GlobalCmd.ResMailClaim);
    public static readonly uint ReqMailClaimAll = MsgId.Make(Module.Mail, GlobalCmd.ReqMailClaimAll);
    public static readonly uint ResMailClaimAll = MsgId.Make(Module.Mail, GlobalCmd.ResMailClaimAll);

    public static readonly uint ReqAuctionList = MsgId.Make(Module.Trade, GlobalCmd.ReqAuctionList);
    public static readonly uint ResAuctionList = MsgId.Make(Module.Trade, GlobalCmd.ResAuctionList);
    public static readonly uint ReqAuctionSell = MsgId.Make(Module.Trade, GlobalCmd.ReqAuctionSell);
    public static readonly uint ResAuctionSell = MsgId.Make(Module.Trade, GlobalCmd.ResAuctionSell);
    public static readonly uint ReqAuctionBuy = MsgId.Make(Module.Trade, GlobalCmd.ReqAuctionBuy);
    public static readonly uint ResAuctionBuy = MsgId.Make(Module.Trade, GlobalCmd.ResAuctionBuy);
    public static readonly uint ReqAuctionCancel = MsgId.Make(Module.Trade, GlobalCmd.ReqAuctionCancel);
    public static readonly uint ReqAuctionBid = MsgId.Make(Module.Trade, GlobalCmd.ReqAuctionBid);
    public static readonly uint ResAuctionBid = MsgId.Make(Module.Trade, GlobalCmd.ResAuctionBid);
    public static readonly uint ResAuctionCancel = MsgId.Make(Module.Trade, GlobalCmd.ResAuctionCancel);

    public static readonly uint ReqRankTop = MsgId.Make(Module.Rank, GlobalCmd.ReqRankTop);
    public static readonly uint ResRankTop = MsgId.Make(Module.Rank, GlobalCmd.ResRankTop);
    public static readonly uint ReqRankMyRank = MsgId.Make(Module.Rank, GlobalCmd.ReqRankMyRank);
    public static readonly uint ResRankMyRank = MsgId.Make(Module.Rank, GlobalCmd.ResRankMyRank);

    // ---- Activity ----
    public static readonly uint ReqActivityList = MsgId.Make(Module.Activity, ActivityCmd.ReqActivityList);
    public static readonly uint ResActivityList = MsgId.Make(Module.Activity, ActivityCmd.ResActivityList);

    // ---- Life ----
    public static readonly uint ReqLifeInfo = MsgId.Make(Module.Life, LifeCmd.ReqLifeInfo);
    public static readonly uint ResLifeInfo = MsgId.Make(Module.Life, LifeCmd.ResLifeInfo);
    public static readonly uint ReqLifeUnlock = MsgId.Make(Module.Life, LifeCmd.ReqLifeUnlock);
    public static readonly uint ResLifeUnlock = MsgId.Make(Module.Life, LifeCmd.ResLifeUnlock);
    public static readonly uint ReqLifeEquip = MsgId.Make(Module.Life, LifeCmd.ReqLifeEquip);
    public static readonly uint ResLifeEquip = MsgId.Make(Module.Life, LifeCmd.ResLifeEquip);

    // ---- Battle ----
    public static readonly uint ReqArenaInfo = MsgId.Make(Module.Battle, BattleCmd.ReqArenaInfo);
    public static readonly uint ResArenaInfo = MsgId.Make(Module.Battle, BattleCmd.ResArenaInfo);
    public static readonly uint ReqArenaChallenge = MsgId.Make(Module.Battle, BattleCmd.ReqArenaChallenge);
    public static readonly uint ResArenaChallenge = MsgId.Make(Module.Battle, BattleCmd.ResArenaChallenge);

    // ---- Dungeon ----
    public static readonly uint ReqDungeonList = MsgId.Make(Module.Dungeon, DungeonCmd.ReqDungeonList);
    public static readonly uint ResDungeonList = MsgId.Make(Module.Dungeon, DungeonCmd.ResDungeonList);
    public static readonly uint ReqDungeonEnter = MsgId.Make(Module.Dungeon, DungeonCmd.ReqDungeonEnter);
    public static readonly uint ResDungeonEnter = MsgId.Make(Module.Dungeon, DungeonCmd.ResDungeonEnter);
    public static readonly uint ReqDungeonSettle = MsgId.Make(Module.Dungeon, DungeonCmd.ReqDungeonSettle);
    public static readonly uint ResDungeonSettle = MsgId.Make(Module.Dungeon, DungeonCmd.ResDungeonSettle);

    // ---- Home ----
    public static readonly uint ReqHomeInfo = MsgId.Make(Module.Home, HomeCmd.ReqHomeInfo);
    public static readonly uint ResHomeInfo = MsgId.Make(Module.Home, HomeCmd.ResHomeInfo);
    public static readonly uint ReqHomePlace = MsgId.Make(Module.Home, HomeCmd.ReqHomePlace);
    public static readonly uint ResHomePlace = MsgId.Make(Module.Home, HomeCmd.ResHomePlace);
    public static readonly uint ReqHomeVisit = MsgId.Make(Module.Home, HomeCmd.ReqHomeVisit);
    public static readonly uint ResHomeVisit = MsgId.Make(Module.Home, HomeCmd.ResHomeVisit);

    public static readonly uint ReqPullBackpack = MsgId.Make(Module.Item, ItemCmd.ReqPullBackpack);
    public static readonly uint ResBackpack = MsgId.Make(Module.Item, ItemCmd.ResBackpack);
    public static readonly uint ReqEquip = MsgId.Make(Module.Item, ItemCmd.ReqEquip);
    public static readonly uint ResEquip = MsgId.Make(Module.Item, ItemCmd.ResEquip);
    public static readonly uint ReqUnequip = MsgId.Make(Module.Item, ItemCmd.ReqUnequip);
    public static readonly uint ResUnequip = MsgId.Make(Module.Item, ItemCmd.ResUnequip);
    public static readonly uint ReqDestroyItem = MsgId.Make(Module.Item, ItemCmd.ReqDestroyItem);
    public static readonly uint ResDestroyItem = MsgId.Make(Module.Item, ItemCmd.ResDestroyItem);
    public static readonly uint ResItemChanged = MsgId.Make(Module.Item, ItemCmd.ResItemChanged);
    public static readonly uint ReqShopList = MsgId.Make(Module.Item, ItemCmd.ReqShopList);
    public static readonly uint ResShopList = MsgId.Make(Module.Item, ItemCmd.ResShopList);
    public static readonly uint ReqShopBuy = MsgId.Make(Module.Item, ItemCmd.ReqShopBuy);
    public static readonly uint ResShopBuy = MsgId.Make(Module.Item, ItemCmd.ResShopBuy);
    public static readonly uint ReqEquipStrengthen = MsgId.Make(Module.Item, ItemCmd.ReqEquipStrengthen);
    public static readonly uint ResEquipStrengthen = MsgId.Make(Module.Item, ItemCmd.ResEquipStrengthen);

    public static readonly uint ReqCast = MsgId.Make(Module.Fight, FightCmd.ReqCast);
    public static readonly uint ResCast = MsgId.Make(Module.Fight, FightCmd.ResCast);
    public static readonly uint ResCastStart = MsgId.Make(Module.Fight, FightCmd.ResCastStart);
    public static readonly uint ResCastInterrupt = MsgId.Make(Module.Fight, FightCmd.ResCastInterrupt);
    public static readonly uint ResDamage = MsgId.Make(Module.Fight, FightCmd.ResDamage);
    public static readonly uint ResHeal = MsgId.Make(Module.Fight, FightCmd.ResHeal);
    public static readonly uint ResAuraChange = MsgId.Make(Module.Fight, FightCmd.ResAuraChange);
    public static readonly uint ResDeath = MsgId.Make(Module.Fight, FightCmd.ResDeath);
    public static readonly uint ResRevive = MsgId.Make(Module.Fight, FightCmd.ResRevive);
    public static readonly uint ResCombatBatch = MsgId.Make(Module.Fight, FightCmd.ResCombatBatch);
}
