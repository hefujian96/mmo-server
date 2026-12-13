namespace Mmo.Shared.Common;

/// <summary>业务错误码。0 成功，分段见注释。</summary>
public static class ErrorCode
{
    public const int Ok = 0;

    // 1~999 通用
    public const int InvalidParam = 1;
    public const int NotAuthed = 2;
    public const int InvalidState = 3;
    public const int NotFound = 4;
    public const int RateLimited = 5;
    public const int SystemErr = 6;
    public const int Timeout = 7;
    public const int Kicked = 8;

    // 1001~ 账号
    public const int LoginFailed = 1001;
    public const int TokenExpired = 1002;
    public const int AlreadyOnline = 1003;

    // 2001~ 角色
    public const int PlayerNotFound = 2001;

    // 3001~ 场景
    public const int SceneFull = 3001;
    public const int SceneNotFound = 3002;
        public const int MoveRejected = 3003;

    // ---- 战斗 ----
    public const int OnCooldown = 4001;
    public const int NotEnoughMp = 4002;
    public const int OutOfRange = 4003;
    public const int NoPermission = 4004;
    public const int TargetDead = 4005;

    // ---- 物品 ----
    public const int BagFull = 5001;
    public const int ItemNotFound = 5002;
    public const int NotEnoughItem = 5003;
    public const int CannotEquip = 5004;

    // ---- 社交/交易 ----
    public const int AlreadyInGuild = 6001;
    public const int GuildNotFound = 6002;
    public const int GuildFull = 6003;
    public const int NotEnoughCoin = 6004;
    public const int AuctionSold = 6005;
    public const int MailAlreadyClaimed = 6006;

    // ---- 聊天 ----
    public const int ChatMuted = 7001;
    public const int ChatTargetOffline = 7002;
    public const int ChatNoGuild = 7003;
    public const int ChatNotInScene = 7004;
    public const int ChatTooFast = 7005;
    public const int ChatBlocked = 7006;
}


public enum CharacterStatus : byte
{
    Idle = 0,
    Run = 1,
    Dead = 2,
}

public enum LeaveReason : byte
{
    Disconnect = 0,
    Transfer = 1,
    Logout = 2,
    Timeout = 3,
}

/// <summary>网关会话状态机。</summary>
public enum SessionState : byte
{
    Connected = 0,
    Authed = 1,
    InBase = 2,
    InScene = 3,
}

public static class MmoConst
{
    /// <summary>逻辑帧率。</summary>
    public const int TickRate = 20;

    /// <summary>位置采样/广播 tick 间隔（1/2 → 10Hz）。</summary>
    public const int BroadcastEveryNTick = 2;

    /// <summary>自己位置校正帧率（逻辑帧的 1/2 → 10Hz）。</summary>
    public const int SelfSyncEveryNTick = 2;

    /// <summary>怪物状态采样帧率（逻辑帧的 1/4 → 5Hz）；再叠加"有变化才发"。</summary>
    public const int MonsterStateEveryNTick = 4;

    /// <summary>按玩家聚合包的发送间隔（1/2 → 100ms）。</summary>
    public const int AggregateEveryNTick = 2;

    /// <summary>
    /// 场景内 MP 自然回复（每秒）。只有进图/复活/升级才回蓝的话，
    /// 持续战斗压测里玩家放完 10 个技能就永久空蓝，战斗量级根本起不来。
    /// </summary>
    public const int MpRegenPerSec = 8;

    /// <summary>MP 回复结算间隔（1/20 帧率 → 1 秒）。</summary>
    public const int RegenEveryNTick = 20;

    /// <summary>AOI 格子大小（单位）。</summary>
    public const int AoiCellSize = 24;

    /// <summary>地图半径（正方形地图边长的一半）。</summary>
    public const float MapHalfSize = 1024f;

    /// <summary>玩家移动速度（单位/秒）。</summary>
    public const float PlayerSpeed = 12f;

    /// <summary>心跳间隔（毫秒）。</summary>
    public const int HeartbeatIntervalMs = 10_000;

    /// <summary>服务端判定超时（毫秒）。</summary>
    public const int SessionTimeoutMs = 30_000;

    /// <summary>每连接每秒包数上限。</summary>
    public const int PacketsPerSecond = 60;

    /// <summary>场景内玩家超过这么久没有任何 RPC/心跳，判定为幽灵（网关崩溃兜底）。</summary>
    public const int PlayerTimeoutMs = 90_000;

    /// <summary>幽灵扫描间隔（1/20 帧率 → 1 秒）。</summary>
    public const int PlayerTimeoutScanEveryNTick = 20;

    /// <summary>网关给场景发送"玩家还活着"的间隔。</summary>
    public const int SceneTouchIntervalMs = 30_000;
}
