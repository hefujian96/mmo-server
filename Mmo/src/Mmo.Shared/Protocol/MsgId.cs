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

    public static readonly uint ReqMoveTo = MsgId.Make(Module.Scene, SceneCmd.ReqMoveTo);
    public static readonly uint ResMoveTo = MsgId.Make(Module.Scene, SceneCmd.ResMoveTo);
    public static readonly uint ResSyncStatus = MsgId.Make(Module.Scene, SceneCmd.ResSyncStatus);
    public static readonly uint ResEnterAOI = MsgId.Make(Module.Scene, SceneCmd.ResEnterAOI);
    public static readonly uint ResLeaveAOI = MsgId.Make(Module.Scene, SceneCmd.ResLeaveAOI);
    public static readonly uint ResEntityEnter = MsgId.Make(Module.Scene, SceneCmd.ResEntityEnter);
    public static readonly uint ResEntityLeave = MsgId.Make(Module.Scene, SceneCmd.ResEntityLeave);
    public static readonly uint ResEntitySync = MsgId.Make(Module.Scene, SceneCmd.ResEntitySync);
}
