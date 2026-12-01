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

    public BaseService(IPlayerStore store)
    {
        _store = store;
    }

    public Task<PlayerListResult> GetPlayerListAsync(long accountId)
    {
        var list = new List<PlayerBrief>();
        foreach (var p in _store.GetPlayersOfAccount(accountId))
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
            var p = _store.GetOrCreatePlayer(accountId);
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

        return Task.FromResult(new PlayerListResult
        {
            Code = list.Count > 0 ? ErrorCode.Ok : ErrorCode.PlayerNotFound,
            Players = list.ToArray(),
        });
    }

    public Task<SelectResult> SelectPlayerAsync(long playerId)
    {
        var p = _store.GetPlayer(playerId);
        if (p == null)
            return Task.FromResult(new SelectResult { Code = ErrorCode.PlayerNotFound });

        return Task.FromResult(new SelectResult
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
        });
    }

    public Task<SpatialSnapshot> GetSpatialAsync(long playerId, int preferredMapId)
    {
        var p = _store.GetPlayer(playerId);
        if (p == null) return Task.FromResult<SpatialSnapshot>(null);

        // M1：进场景时回满血（没有战斗，先这样）
        p.Hp = p.MaxHp;
        p.Mp = p.MaxMp;

        // 出生点：地图原点附近随机偏移，避免所有人叠在一点
        int mapId = preferredMapId > 0 ? preferredMapId : p.MapId;
        float spawnX = (float)(_rng.NextDouble() * 200 - 100);
        float spawnZ = (float)(_rng.NextDouble() * 200 - 100);

        return Task.FromResult(new SpatialSnapshot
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
        });
    }

    public void MarkOffline(long playerId)
    {
        // M1：数据由 PlayerStore 的定时落盘覆盖；这里只记日志。
        Log.Debug($"[base] player {playerId} offline");
    }

    /// <summary>下线时把最新位置写回（场景侧调用）。</summary>
    public void SavePosition(long playerId, int mapId, float x, float z)
        => _store.UpdatePosition(playerId, mapId, x, z);
}
