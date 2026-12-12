using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Server.Data;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;
using Mmo.Shared.Messages;

namespace Mmo.Server.Core.Base;

/// <summary>
/// 玩家长期数据服务。
/// 只负责"取数据 + 组装成协议对象"，不感知位置与战斗。
/// </summary>
public sealed class BaseService : IBaseService
{
    private readonly IPlayerStore _store;
    private readonly DataService _data;

    /// <summary>经验是"读-改-写"，同一玩家的并发请求需要串行。</summary>
    private readonly ConcurrentDictionary<long, object> _gates = new();

    /// <summary>
    /// 短 TTL 的玩家档案缓存。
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

    /// <summary>同步读（带 30 秒缓存），供同步 RPC handler 使用。</summary>
    private PlayerRecord LoadPlayerSync(long playerId)
    {
        if (_recent.TryGetValue(playerId, out var hit) && hit.expireAt > NowMs())
            return hit.rec;

        var p = _store.GetPlayer(playerId);
        if (p != null) _recent[playerId] = (p, NowMs() + RecentTtlMs);
        return p;
    }

    public BaseService(IPlayerStore store, DataService data)
    {
        _store = store;
        _data = data;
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

    public async Task<SelectResult> SelectPlayerAsync(long playerId, long accountId = 0)
    {
        var p = await LoadPlayerAsync(playerId).ConfigureAwait(false);
        if (p == null)
            return new SelectResult { Code = ErrorCode.PlayerNotFound };

        // 归属校验：角色必须属于发起请求的账号（accountId=0 表示内部调用，跳过）。
        // 没有这一步，任何账号拿到 token 都能用别人的 playerId 选角。
        if (accountId != 0 && p.AccountId != accountId)
            return new SelectResult { Code = ErrorCode.NoPermission };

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

    /// <summary>
    /// 取玩家基础资料（**离线可查**：缓存 → MySQL）。
    /// <para>两个调用方：① 资料页（点名字看资料）；② 聊天刷新"名字/等级快照"。</para>
    /// </summary>
    public async Task<PlayerRecord> GetProfileAsync(long playerId)
        => await LoadPlayerAsync(playerId).ConfigureAwait(false);

    /// <summary>批量取资料（好友列表/公会成员补名字，避免 N 次 RPC × N 次查库）。</summary>
    public async Task<List<PlayerRecord>> GetProfilesAsync(long[] pids)
    {
        var list = new List<PlayerRecord>();
        if (pids == null || pids.Length == 0) return list;

        for (int i = 0; i < pids.Length; i++)
        {
            var p = await LoadPlayerAsync(pids[i]).ConfigureAwait(false);
            if (p != null) list.Add(p);
        }

        return list;
    }

    public async Task<SpatialSnapshot> GetSpatialAsync(long playerId, int preferredMapId, long sessionEpoch = 0)
    {
        var p = await LoadPlayerAsync(playerId).ConfigureAwait(false);
        if (p == null) return null;

        // 进场景时回满血
        p.Hp = p.MaxHp;
        p.Mp = p.MaxMp;

        // 出生点：8 个出生区之一 + 60~120 米抖动。
        // 全服都堆在原点 ±15 米时，1200 人的 AOI 视野里几乎有 1000 个玩家，
        // 位置广播扇出会到千万级/秒——分散出生是成本最低的降载手段。
        int mapId = preferredMapId > 0 ? preferredMapId : p.MapId;
        var (spawnX, spawnZ) = Mmo.Game.World.SpawnScatter.Pick(Random.Shared);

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

    public void MarkOffline(long playerId, long sessionEpoch = 0)
    {
        // 下线数据由 DataService 落盘；这里只清临时锁并记日志。
        _gates.TryRemove(playerId, out _);
        Log.Debug($"[base] player {playerId} offline");
    }

    /// <summary>打怪获得经验：改内存 + 入队写库（由 DataService 攒批）。</summary>
    public void GainExp(long playerId, long exp, int level)
    {
        lock (_gates.GetOrAdd(playerId, static _ => new object()))
        {
            var p = LoadPlayerSync(playerId);
            if (p == null) return;

            p.Exp += exp;
            if (level > p.Level) p.Level = level;

            // 缓存里存的是同一个对象：顺手续期，保证连续击杀读到最新经验
            _recent[playerId] = (p, NowMs() + RecentTtlMs);

            _data.Enqueue(DataChange.ForProgress(playerId, p.Level, p.Exp));
            Log.Debug($"[base] gain exp player={playerId} +{exp} level={p.Level} exp={p.Exp}");
        }
    }

    /// <summary>离开场景：位置入队写库（由 DataService 攒批）。</summary>
    public void SavePosition(long playerId, int mapId, float x, float z)
    {
        if (_recent.TryGetValue(playerId, out var hit) && hit.expireAt > NowMs())
        {
            var rec = hit.rec;
            rec.MapId = mapId;
            rec.X = x;
            rec.Z = z;
            _recent[playerId] = (rec, NowMs() + RecentTtlMs);
        }

        _data.Enqueue(DataChange.ForPosition(playerId, mapId, x, z));
    }
}
