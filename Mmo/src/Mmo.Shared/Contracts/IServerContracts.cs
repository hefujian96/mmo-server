using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Shared.Contracts;

/// <summary>玩家进入场景所需的空间快照（不含背包）。</summary>
public sealed class SpatialSnapshot
{
    public long PlayerId;
    public long AccountId;
    public string Name;
    public int Level;
    public long Exp;
    public int Hp;
    public int MaxHp;
    public int Mp;
    public int MaxMp;
    public int MapId;
    public float X;
    public float Z;
}

public sealed class AuthResult
{
    public int Code;
    public long AccountId;
    public string Message;
    public bool Ok => Code == ErrorCode.Ok;
}

public sealed class PlayerListResult
{
    public int Code;
    public PlayerBrief[] Players;
}

public sealed class SelectResult
{
    public long SessionEpoch;
    public int Code;
    public PlayerBrief Player;
    public int Hp;
    public int MaxHp;
    public int Mp;
    public int MaxMp;
}

public sealed class EnterSceneResult
{
    public int Hp, MaxHp, Mp, MaxMp;
    public int Code;
    public long WorldId;
    public int SceneId;
    public float X;
    public float Z;
}

/// <summary>账号服务：token → accountId。</summary>
public interface IAuthService
{
    AuthResult Authenticate(string token);
}

/// <summary>玩家长期数据服务。</summary>
public interface IBaseService
{
    Task<PlayerListResult> GetPlayerListAsync(long accountId);
    Task<SelectResult> SelectPlayerAsync(long playerId, long accountId = 0);
    Task<SpatialSnapshot> GetSpatialAsync(long playerId, int preferredMapId, long sessionEpoch = 0);
    void MarkOffline(long playerId, long sessionEpoch = 0);
}

/// <summary>场景服务。进程内直调与 RPC 实现共用同一签名。</summary>
public interface ISceneService
{
    Task<EnterSceneResult> EnterSceneAsync(SpatialSnapshot snapshot, string pushHost = null, int pushPort = 0, long sceneKey = 0, long sessionEpoch = 0);
    void LeaveScene(long playerId, LeaveReason reason, long sceneKey = 0, long sessionEpoch = 0);
    void MoveTo(long playerId, float x, float z, long sceneKey = 0, long sessionEpoch = 0);

    // ---- 有序版本（C-lite 接口形状）----
    //
    // 契约为"返回时这条消息已经被发出"，调用方按顺序 await 即可保证下游的到达顺序。
    // 默认实现退化为同步投递（进程内直调场景下没有网络乱序问题）。

    Task MoveToAsync(long playerId, float x, float z, long sceneKey = 0, long sessionEpoch = 0) { MoveTo(playerId, x, z, sceneKey, sessionEpoch); return Task.CompletedTask; }

    /// <summary>施法（有序版本）。</summary>
    Task<int> CastAsync(long playerId, int skillId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0) { Cast(playerId, skillId, targetWorldId, sceneKey, sessionEpoch); return Task.FromResult(0); }

    /// <summary>普通攻击（有序版本）。</summary>
    Task AttackAsync(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0) { Attack(playerId, targetWorldId, sceneKey, sessionEpoch); return Task.CompletedTask; }

    /// <summary>拾取（有序版本）。</summary>
    Task<int> PickupAsync(long playerId, long dropWorldId, long sceneKey = 0, long sessionEpoch = 0) { Pickup(playerId, dropWorldId, sceneKey, sessionEpoch); return Task.FromResult(0); }

    // ---- 战斗 ----

    /// <summary>释放技能（结果由场景直接回包，不走返回值）。</summary>
    void Cast(long playerId, int skillId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0);

    /// <summary>普通攻击。</summary>
    void Attack(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0);

    /// <summary>拾取掉落物。</summary>
    void Pickup(long playerId, long dropWorldId, long sceneKey = 0, long sessionEpoch = 0);

    /// <summary>设置当前目标（只影响服务端 AI 判定）。</summary>
    void SetTarget(long playerId, long targetWorldId, long sceneKey = 0, long sessionEpoch = 0);

    /// <summary>玩家存活心跳：网关定期调用，场景据此刷新 TTL，防止网关崩溃后留下幽灵。</summary>
    void Touch(long playerId, long sceneKey = 0, long sessionEpoch = 0);

    /// <summary>
    /// 背压反馈：网关告诉场景"这个玩家的下行通道堵了"。
    /// <para>level 0 = 正常；1 = 降频（丢弃部分高频状态包）。</para>
    /// </summary>
    void SetCongestion(long playerId, byte level, long sceneKey = 0, long sessionEpoch = 0);
}

/// <summary>场景 → 客户端 的下行通道。由网关实现。</summary>
public interface IClientDownlink
{
    /// <summary>发给单个玩家。玩家不在线时静默丢弃。</summary>
    void Send(long playerId, uint msgId, IMessage msg);

    /// <summary>批量发送：编码一次，多人复用。</summary>
    void Broadcast(IReadOnlyList<long> playerIds, uint msgId, IMessage msg);
}
/// <summary>
/// 资产服务。Gateway 只依赖这个接口，不依赖 Core 实现。
/// </summary>
public interface IAssetService
{
    /// <summary>取背包快照（含金币、装备位）。</summary>
    Messages.ResBackpack GetBackpack(long playerId);

    int Equip(long playerId, long instanceId, string traceId);
    int Unequip(long playerId, byte slot, string traceId);
    int Destroy(long playerId, long instanceId, int num, string traceId);
    int AddItem(long playerId, int tid, int num, string reason, string traceId);
    int AddCoin(long playerId, long delta, string reason, string traceId);

    /// <summary>装备加成汇总（用于 ResEquip 回包）。</summary>
    void GetEquipSummary(long playerId, out int attack, out int defense, out int maxHp);
}
