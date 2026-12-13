using System;
using System.Linq;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Game.Combat;
using Mmo.Game.Items;
using Mmo.Server.Core.Base;
using Mmo.Server.Data;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;
using Mmo.Shared.Redis;

namespace Mmo.Server.BaseHost;

/// <summary>
/// Base 进程。
/// <para>
/// 职责：**玩家长期数据**——角色列表、选角、空间快照、背包、装备、金币、经验。
/// 不碰：网络、场景、战斗、拍卖邮件（那些在别的进程）。
/// </para>
/// <para>
/// 只通过 RPC 对外；所有写库走 DataService（批量/分级/背压）。
/// </para>
/// </summary>
internal static class Program
{
        private static IPlayerStore _store;
    private static BaseService _base;
    private static AssetService _assets;
    private static DataService _data;
    private static RpcServer _rpc;
    private static readonly CancellationTokenSource Recovery = new();

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7201;
        string cs = EnvConfig.MySql();

        // Base 仍有 10 个同步 RPC 处理器，高并发下需要池线程兜底。
        ThreadPool.GetMinThreads(out int bw, out int bio);
        ThreadPool.SetMinThreads(Math.Max(bw, 200), Math.Max(bio, 200));

        Log.Info("================ Base 启动 ================");

        // 只允许 MySQL：连不上直接失败退出，不做文件兜底
        try
        {
            _store = StoreFactory.Create(cs);
            string configured = Environment.GetEnvironmentVariable("MMO_BASE_NODE_ID") ?? "1";
            if (!byte.TryParse(configured, out byte machine)) throw new ArgumentException("MMO_BASE_NODE_ID must be 0..255");
            ItemIdGen.Configure(machine, new ItemIdClock(cs, machine).Reserve);
            Log.Info($"[base] itemNode={machine}");
        }
        catch (Exception ex)
        {
            Log.Error($"[base] 存储初始化失败，拒绝启动：{ex.Message}");
            return 1;
        }

        // Data 是独立进程：Base 只攒批，SQL 由 DataHost 执行
        _data = new DataService(cs, new RemoteDataWriter());
        _data.Start();

        _base = new BaseService(_store, _data);

        var itemCfgPath = ItemConfig.FindDefaultFile(baseDir);
        var itemCfg = itemCfgPath != null ? ItemConfig.LoadFromFile(itemCfgPath) : null;
        itemCfg ??= ItemConfig.Empty;
        ItemConfig.Current = itemCfg;

        var repo = new PlayerDataRepository(cs, itemCfg);
        _assets = new AssetService(repo, _data, itemCfg,
            checkVersions: Environment.GetEnvironmentVariable("MMO_BASE_MULTI") == "1");

        _rpc = new RpcServer("base", port)
        {
            SplitPlayerLists = Environment.GetEnvironmentVariable("MMO_BASE_PLAYER_LIST_LANES") == "4"
        };
        Log.Info($"[base] playerListLanes={(_rpc.SplitPlayerLists ? 4 : 1)}");
        Register();
        _rpc.Start();
        _ = RecoverRewardsAsync(new RewardOrders(cs), Recovery.Token);
        _ = SweepCachesAsync(Recovery.Token);

        Log.Info($"[base] rankEnabled={RankWriter.Enabled}");
        Log.Info($"[base] 端口 {port}，方法 {_rpc.MethodCount} 个，存储={_store.Kind}");
        Log.Info("================ 启动完成 ================");

        using var stop = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; Shutdown(); stop.Set(); };

        try
        {
            var reg = System.Runtime.InteropServices.PosixSignalRegistration.Create(
                System.Runtime.InteropServices.PosixSignal.SIGTERM,
                ctx => { ctx.Cancel = true; Shutdown(); stop.Set(); });
            stop.Wait();
            reg.Dispose();
        }
        catch (PlatformNotSupportedException)
        {
            stop.Wait();
        }

        return 0;
    }

    private static async Task SweepCachesAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                long now = Environment.TickCount64;
                int profiles = _base.SweepProfiles(now), scheduled = 0;
                foreach (long pid in _assets.IdlePlayers(now))
                {
                    if (scheduled >= 2048 || ct.IsCancellationRequested) break;
                    if (_rpc.TryMaintenance(pid, () => _assets.EvictIfIdle(pid, Environment.TickCount64))) scheduled++;
                }
                Log.Info($"[base] players={_assets.CachedCount} profilesExpired={profiles} evictionsQueued={scheduled} {_data.Stats}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task RecoverRewardsAsync(RewardOrders orders, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    var batch = await orders.ClaimDueAsync();
                    var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 };
                    await Parallel.ForEachAsync(batch.GroupBy(o => o.PlayerId), options, async (player, token) =>
                    {
                        foreach (var order in player)
                        {
                            token.ThrowIfCancellationRequested();
                            try { await order.DeliverAsync(Trace.Next()); }
                            catch (Exception ex) when (!token.IsCancellationRequested)
                            {
                                Log.Error($"[base] 奖励恢复失败 pid={order.PlayerId} cmd={order.CommandId}", ex);
                            }
                        }
                    });
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Error("[base] 恢复奖励单失败", ex);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static void Shutdown()
    {
        Log.Info("[base] 正在关闭…");
        Recovery.Cancel();
        try { _rpc?.Dispose(); } catch { }
        try { _assets?.Dispose(); } catch { }
        try { _data?.Dispose(); } catch { }
        Log.Info("[base] 关闭完成");
    }

    // =================================================================
    //  RPC 注册
    // =================================================================

    /// <summary>
    /// 预热玩家数据（异步）。冷加载走 <see cref="AssetService.GetAsync"/>，
    /// 不占用 RPC 车道的线程；预热后下面的同步资产方法必定是缓存命中。
    /// </summary>
    private static Task EnsurePlayerAsync(long pid) => _assets.GetAsync(pid);

    private static void Register()
    {
        _rpc.Register(RpcMethod.PlayerList, async env =>
        {
            long acc = RpcCodec.AccOf(env.OpId);
            var r = await _base.GetPlayerListAsync(acc).ConfigureAwait(false);
            return Ok(new ResPlayerList { Code = r.Code, Players = r.Players });
        });

        _rpc.Register(RpcMethod.SelectPlayer, async env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var r = await _base.SelectPlayerAsync(pid, RpcCodec.AccOf(env.OpId)).ConfigureAwait(false);
            long epoch = 0;
            if (r.Code == ErrorCode.Ok)
            {
                epoch = await PlayerSessions.Live.ClaimAsync(pid);
                if (!await _data.FenceAsync(pid, epoch))
                    return new RpcEnvelope { Code = 503, Error = "Position fence not confirmed" };
            }
            return Ok(new ResSelectPlayer
            {
                SessionEpoch = epoch,
                Code = r.Code,
                Player = r.Player,
                Hp = r.Hp,
                MaxHp = r.MaxHp,
                Mp = r.Mp,
                MaxMp = r.MaxMp,
            });
        });

        _rpc.Register(RpcMethod.GetSpatial, async env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            if (!await PlayerSessions.Live.IsCurrentAsync(pid, env.SessionEpoch).ConfigureAwait(false))
                return new RpcEnvelope { Code = ErrorCode.AlreadyOnline, Error = "Stale session" };
            var req = RpcCodec.Deserialize<RpcSpatialReq>(env.Payload);
            var s = await _base.GetSpatialAsync(pid, req.MapId).ConfigureAwait(false);

            if (s == null) return Ok(new RpcSpatialResp { Code = ErrorCode.PlayerNotFound });

            // 玩家进图时刷新排行（Base 拥数据，直接写 ZSET）
            var pd = await _assets.GetAsync(pid);
            if (RankWriter.Enabled && pd != null) RankWriter.Publish(pid, pd.Name, pd.Level, pd.Coin);

            return Ok(new RpcSpatialResp
            {
                Code = ErrorCode.Ok,
                PlayerId = s.PlayerId,
                AccountId = s.AccountId,
                Name = s.Name,
                Level = pd?.Level ?? s.Level,
                Exp = pd?.Exp ?? s.Exp,
                Hp = s.Hp,
                MaxHp = s.MaxHp,
                Mp = s.Mp,
                MaxMp = s.MaxMp,
                MapId = s.MapId,
                X = s.X,
                Z = s.Z,
            });
        });

        _rpc.Register(RpcMethod.Backpack, async env =>
        {
            await EnsurePlayerAsync(RpcCodec.PidOf(env.OpId));

            long pid = RpcCodec.PidOf(env.OpId);
            return Ok(_assets.GetBackpack(pid));
        });

        _rpc.Register(RpcMethod.AssetResult, _assets.QueryAsync);
        foreach (var method in AssetMethods.Mutations)
        {
            _rpc.Register(method, async env =>
            {
                var result = await _assets.ExecuteAsync(env);
                if (method is RpcMethod.GainExp or RpcMethod.GrantReward)
                    _base.InvalidateProfile(RpcCodec.PidOf(env.OpId));
                if (RankWriter.Enabled && result.Code == 0 && method is RpcMethod.GainExp or RpcMethod.AddCoin or RpcMethod.TradeSettlement
                    or RpcMethod.GrantReward or RpcMethod.EquipStrengthen or RpcMethod.ShopPurchase or RpcMethod.CommitBid)
                {
                    var pd = await _assets.GetAsync(RpcCodec.PidOf(env.OpId));
                    if (pd != null) RankWriter.Publish(pd.PlayerId, pd.Name, pd.Level, pd.Coin);
                }
                return result;
            });
        }

        _rpc.Register(RpcMethod.SavePosition, async env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcSavePosReq>(env.Payload);
            var row = new PositionRow { PlayerId = pid, Epoch = env.SessionEpoch, Sequence = req.Sequence,
                MapId = req.MapId, X = req.X, Z = req.Z };
            if (!row.Valid) return new RpcEnvelope { Code = 400, Error = "Invalid position" };
            var owner = await PlayerSessions.Live.CurrentEpochAsync(pid);
            // 恢复离场待办时租约可能过期，仍由 MySQL 代次阻止旧会话写入。
            if (owner != row.Epoch && (owner != 0 || row.Sequence != RpcSavePosReq.Final))
                return new RpcEnvelope { Code = ErrorCode.AlreadyOnline, Error = "Stale session" };
            var state = await _base.SavePositionAsync(row);
            var reply = Ok(new RpcPositionResult { Status = state, Epoch = row.Epoch, Sequence = row.Sequence });
            reply.Code = state switch
            {
                PositionStatus.Accepted or PositionStatus.Committed => 0,
                PositionStatus.Rejected => 503,
                PositionStatus.Unknown => 504,
                PositionStatus.Missing => 404,
                _ => 409
            };
            return reply;
        });

        _rpc.Register(RpcMethod.Offline, async env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            if (!await PlayerSessions.Live.IsCurrentAsync(pid, env.SessionEpoch).ConfigureAwait(false))
                return new RpcEnvelope { Code = ErrorCode.AlreadyOnline, Error = "Stale session" };
            _base.MarkOffline(pid);
            _assets.Unload(pid);
            return Ok(new RpcAck());
        });

        // 玩家资料：离线也能查（缓存 → MySQL）。
        // 资料页（点名字看资料）和聊天里"名字/等级快照"的刷新都走这一个接口。
        _rpc.Register(RpcMethod.PlayerProfile, async env =>
        {
            var req = RpcCodec.Deserialize<RpcProfileReq>(env.Payload);
            var p = await _base.GetProfileAsync(req.TargetPid).ConfigureAwait(false);
            if (p == null) return Ok(new RpcProfileResp { Code = ErrorCode.PlayerNotFound });

            return Ok(new RpcProfileResp
            {
                Code = ErrorCode.Ok,
                PlayerId = p.PlayerId,
                Name = p.Name,
                Level = p.Level,
                Job = p.Job,
                MapId = p.MapId,
            });
        });

        // 批量版：好友列表/公会成员补名字（一次 RPC 顶 N 次）
        _rpc.Register(RpcMethod.PlayerProfiles, async env =>
        {
            var req = RpcCodec.Deserialize<RpcProfilesReq>(env.Payload);
            var list = await _base.GetProfilesAsync(req.Pids).ConfigureAwait(false);

            var items = new RpcProfileResp[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                items[i] = new RpcProfileResp
                {
                    Code = ErrorCode.Ok,
                    PlayerId = p.PlayerId,
                    Name = p.Name,
                    Level = p.Level,
                    Job = p.Job,
                    MapId = p.MapId,
                };
            }

            return Ok(new RpcProfilesResp { Items = items });
        });

        // ---------------- P2：战力快照（Battle 用） ----------------
        _rpc.Register(RpcMethod.PlayerStats, async env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcPlayerStatsReq>(env.Payload);
            long target = req.PlayerId > 0 ? req.PlayerId : pid;

            var pd = await _assets.GetAsync(target);
            if (pd == null) return Ok(new RpcPlayerStatsResp { Code = ErrorCode.PlayerNotFound, PlayerId = target });

            int atk = pd.EquipAttack, def = pd.EquipDefense, hp = pd.MaxHp;

            return Ok(new RpcPlayerStatsResp
            {
                Code = ErrorCode.Ok,
                PlayerId = target,
                Name = pd.Name ?? "",
                Level = pd.Level,
                Attack = atk,
                Defense = def,
                MaxHp = hp > 0 ? hp : pd.MaxHp,
            });
        });
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}
