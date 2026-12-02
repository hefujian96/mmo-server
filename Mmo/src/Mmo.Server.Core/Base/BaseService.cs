using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;

namespace Mmo.Server.Core.Base;

/// <summary>
/// 玩家长期数据服务（M1 版本）。
/// 只负责"取数据 + 组装成协议对象"，不感知位置与战斗。
/// </summary>
public sealed class BaseService : IBaseService
{
    private readonly IPlayerStore _store;
    private readonly Random _rng = new();

    /// <summary>
    /// 短 TTL 的玩家档案缓存（M5-12）。
    /// <para>
    /// 登录链路会连续查同一个玩家两次：<c>SelectPlayer</c> 一次、<c>GetSpatial</c> 再一次。
    /// 这里缓存 30 秒，把"进图"的那次查询消掉。
    /// </para>
    /// <para>
    /// **只缓存读结果**，写路径（位置/经验/物品）都会主动失效，不会有脏读。
    /// </para>
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (PlayerRecord rec, long expireAt)> _recent = new();

    private const int RecentTtlMs = 30_000;

    private static long NowMs() => Environment.TickCount64;

    private async Task<PlayerRecord> LoadPlayerAsync(long playerId)
    {
        if (_recent.TryGetValue(playerId, out var hit) && hit.expireAt > NowMs())
            return hit.rec;

        var p = await _store.GetPlayerAsync(playerId).ConfigureAwait(false);
        if (p != null) _recent[playerId] = (p, NowMs() + RecentTtlMs);
        return p;
    }

    /// <summary>写路径后失效缓存。</summary>
    private void Invalidate(long playerId) => _recent.TryRemove(playerId, out _);

    public BaseService(IPlayerStore store)
    {
        _store = store;
    }

    public async Task<PlayerListResult> GetPlayerListAsync(long accountId)
    {
        var list = new List<PlayerBrief>();
        foreach (var p in await _store.GetPlayersOfAccountAsync(accountId).ConfigureAwait(false))
        {
            list.Add(new PlayerBrief
            {
                PlayerId = p.PlayerId,
                Name = p.Name,
                Level = p.Level,
                Job = p.Job,
                MapId = p.MapId,
            });
        }

        // 兜底：账号还没有角色就自动建一个
        if (list.Count == 0)
        {
            var p = await _store.GetOrCreatePlayerAsync(accountId).ConfigureAwait(false);
            if (p != null)
            {
                list.Add(new PlayerBrief
                {
                    PlayerId = p.PlayerId,
                    Name = p.Name,
                    Level = p.Level,
                    Job = p.Job,
                    MapId = p.MapId,
                });
            }
        }

        return new PlayerListResult
        {
            Code = list.Count > 0 ? ErrorCode.Ok : ErrorCode.PlayerNotFound,
            Players = list.ToArray(),
        };
    }

    public async Task<SelectResult> SelectPlayerAsync(long playerId)
    {
        var p = await LoadPlayerAsync(playerId).ConfigureAwait(false);
        if (p == null)
            return new SelectResult { Code = ErrorCode.PlayerNotFound };

        return new SelectResult
        {
            Code = ErrorCode.Ok,
            Player = new PlayerBrief
            {
                PlayerId = p.PlayerId,
                Name = p.Name,
                Level = p.Level,
                Job = p.Job,
                MapId = p.MapId,
            },
            Hp = p.Hp,
            MaxHp = p.MaxHp,
            Mp = p.Mp,
            MaxMp = p.MaxMp,
        };
    }

    public async Task<SpatialSnapshot> GetSpatialAsync(long playerId, int preferredMapId)
    {
        var p = await LoadPlayerAsync(playerId).ConfigureAwait(false);
        if (p == null) return null;

        // M1：进场景时回满血（没有战斗，先这样）
        p.Hp = p.MaxHp;
        p.Mp = p.MaxMp;

        // 出生点：地图原点附近随机偏移，避免所有人叠在一点
        int mapId = preferredMapId > 0 ? preferredMapId : p.MapId;
        float spawnX = (float)(_rng.NextDouble() * 30 - 15);   // 主城原点附近 ±15
        float spawnZ = (float)(_rng.NextDouble() * 30 - 15);

        return new SpatialSnapshot
        {
            PlayerId = p.PlayerId,
            AccountId = p.AccountId,
            Name = p.Name,
            Level = p.Level,
            Hp = p.Hp,
            MaxHp = p.MaxHp,
            Mp = p.Mp,
            MaxMp = p.MaxMp,
            MapId = mapId,
            X = spawnX,
            Z = spawnZ,
        };
    }

    public void MarkOffline(long playerId)
    {
        // M1：数据由 PlayerStore 的定时落盘覆盖；这里只记日志。
        Log.Debug($"[base] player {playerId} offline");
    }

    /// <summary>下线时把最新位置写回（场景侧调用）。</summary>
    /// <summary>打怪获得经验（M2：直接写库；M3 换 DataService 批量写）。</summary>
    public void GainExp(long playerId, long exp, int level)
    {
        Invalidate(playerId);
        var p = _store.GetPlayer(playerId);
        if (p == null) return;
        long newExp = p.Exp + exp;
        _store.UpdateProgress(playerId, level, newExp);
        Log.Debug($"[base] gain exp player={playerId} +{exp} level={level} exp={newExp}");
    }

    /// <summary>拾取物品（M2：直接写库；M3 换成背包实例）。</summary>
    public void AddItem(long playerId, int tid, int num, long instanceId)
    {
        _store.AddItem(playerId, tid, num);
        Log.Debug($"[base] add item player={playerId} tid={tid} num={num} inst={instanceId}");
    }

    public void SavePosition(long playerId, int mapId, float x, float z)
    {
        Invalidate(playerId);
        _store.UpdatePosition(playerId, mapId, x, z);
    }
}
