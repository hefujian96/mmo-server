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

    // ---- M2 ----
    public const ushort ReqAttack = 120;        // 普攻（无读条）
    public const ushort ReqPickup = 122;
    public const ushort ResPickup = 123;
    public const ushort ResMonsterState = 124;  // 怪物状态同步（5Hz）
    public const ushort ResDropSpawn = 126;     // 掉落物出现
}

/// <summary>Item 模块命令号（M3）。</summary>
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
}

/// <summary>Fight 模块命令号（M2）。</summary>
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
}

/// <summary>常用消息号的便捷常量。</summary>
public static class Msg
{
    public static readonly uint ReqHeartbeat = MsgId.Make(Module.System, SystemCmd.ReqHeartbeat);
    public static readonly uint ResHeartbeat = MsgId.Make(Module.System, SystemCmd.ResHeartbeat);
    public static readonly uint ReqAuth = MsgId.Make(Module.System, SystemCmd.ReqAuth);
    public static readonly uint ResAuth = MsgId.Make(Module.System, SystemCmd.ResAuth);
    public static readonly uint NotifyKick = MsgId.Make(Module.System, SystemCmd.NotifyKick);

    public static readonly uint ReqPlayerList = MsgId.Make(Module.Player, PlayerCmd.ReqPlayerList);
    public static readonly uint ResPlayerList = MsgId.Make(Module.Player, PlayerCmd.ResPlayerList);
    public static readonly uint ReqSelectPlayer = MsgId.Make(Module.Player, PlayerCmd.ReqSelectPlayer);
    public static readonly uint ResSelectPlayer = MsgId.Make(Module.Player, PlayerCmd.ResSelectPlayer);
    public static readonly uint ReqEnterScene = MsgId.Make(Module.Player, PlayerCmd.ReqEnterScene);
    public static readonly uint ResEnterScene = MsgId.Make(Module.Player, PlayerCmd.ResEnterScene);
    public static readonly uint ResPlayerVitals = MsgId.Make(Module.Player, PlayerCmd.ResPlayerVitals);
    public static readonly uint ResExpGain = MsgId.Make(Module.Player, PlayerCmd.ResExpGain);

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

    public static readonly uint ReqPullBackpack = MsgId.Make(Module.Item, ItemCmd.ReqPullBackpack);
    public static readonly uint ResBackpack = MsgId.Make(Module.Item, ItemCmd.ResBackpack);
    public static readonly uint ReqEquip = MsgId.Make(Module.Item, ItemCmd.ReqEquip);
    public static readonly uint ResEquip = MsgId.Make(Module.Item, ItemCmd.ResEquip);
    public static readonly uint ReqUnequip = MsgId.Make(Module.Item, ItemCmd.ReqUnequip);
    public static readonly uint ResUnequip = MsgId.Make(Module.Item, ItemCmd.ResUnequip);
    public static readonly uint ReqDestroyItem = MsgId.Make(Module.Item, ItemCmd.ReqDestroyItem);
    public static readonly uint ResDestroyItem = MsgId.Make(Module.Item, ItemCmd.ResDestroyItem);
    public static readonly uint ResItemChanged = MsgId.Make(Module.Item, ItemCmd.ResItemChanged);

    public static readonly uint ReqCast = MsgId.Make(Module.Fight, FightCmd.ReqCast);
    public static readonly uint ResCast = MsgId.Make(Module.Fight, FightCmd.ResCast);
    public static readonly uint ResCastStart = MsgId.Make(Module.Fight, FightCmd.ResCastStart);
    public static readonly uint ResCastInterrupt = MsgId.Make(Module.Fight, FightCmd.ResCastInterrupt);
    public static readonly uint ResDamage = MsgId.Make(Module.Fight, FightCmd.ResDamage);
    public static readonly uint ResHeal = MsgId.Make(Module.Fight, FightCmd.ResHeal);
    public static readonly uint ResAuraChange = MsgId.Make(Module.Fight, FightCmd.ResAuraChange);
    public static readonly uint ResDeath = MsgId.Make(Module.Fight, FightCmd.ResDeath);
    public static readonly uint ResRevive = MsgId.Make(Module.Fight, FightCmd.ResRevive);
}
