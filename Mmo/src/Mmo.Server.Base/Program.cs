using System;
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
    private const string DefaultCs =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;Pooling=true;MinimumPoolSize=2;MaximumPoolSize=20;";

    private static IPlayerStore _store;
    private static BaseService _base;
    private static AssetService _assets;
    private static DataService _data;
    private static RpcServer _rpc;
    private static ShopConfig _shop;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7201;
        string cs = Environment.GetEnvironmentVariable("MMO_MYSQL") ?? DefaultCs;

        ItemIdGen.Configure(1);

        // Base 仍有 10 个同步 RPC 处理器，高并发下需要池线程兜底。
        ThreadPool.GetMinThreads(out int bw, out int bio);
        ThreadPool.SetMinThreads(Math.Max(bw, 200), Math.Max(bio, 200));

        Log.Info("================ Base 启动 ================");

        // 只允许 MySQL：连不上直接失败退出，不做文件兜底
        try
        {
            _store = StoreFactory.Create(cs);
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
        _assets = new AssetService(repo, _data, itemCfg);

        // 简单商店（金币购买）：配置缺失时用空商店，不影响启动
        var shopCfgPath = ShopConfig.FindDefaultFile(baseDir);
        _shop = (shopCfgPath != null ? ShopConfig.LoadFromFile(shopCfgPath) : null) ?? ShopConfig.Empty();

        _rpc = new RpcServer("base", port);
        Register();
        _rpc.Start();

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

    private static void Shutdown()
    {
        Log.Info("[base] 正在关闭…");
        try { _rpc?.Dispose(); } catch { }
        try { _assets?.Dispose(); } catch { }
        try { _data?.Dispose(); } catch { }
        Log.Info("[base] 关闭完成");
    }

    // =================================================================
    //  RPC 注册
    // =================================================================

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
            var r = await _base.SelectPlayerAsync(pid).ConfigureAwait(false);
            return Ok(new ResSelectPlayer
            {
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
            var req = RpcCodec.Deserialize<RpcSpatialReq>(env.Payload);
            var s = await _base.GetSpatialAsync(pid, req.MapId).ConfigureAwait(false);

            if (s == null) return Ok(new RpcSpatialResp { Code = ErrorCode.PlayerNotFound });

            // 玩家进图时刷新排行（Base 拥数据，直接写 ZSET）
            var pd = _assets.Get(pid);
            if (pd != null) RankWriter.Publish(pid, pd.Name, pd.Level, pd.Coin);

            return Ok(new RpcSpatialResp
            {
                Code = ErrorCode.Ok,
                PlayerId = s.PlayerId,
                AccountId = s.AccountId,
                Name = s.Name,
                Level = s.Level,
                Hp = s.Hp,
                MaxHp = s.MaxHp,
                Mp = s.Mp,
                MaxMp = s.MaxMp,
                MapId = s.MapId,
                X = s.X,
                Z = s.Z,
            });
        });

        _rpc.Register(RpcMethod.Backpack, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            return Ok(_assets.GetBackpack(pid));
        });

        _rpc.Register(RpcMethod.Equip, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<ReqEquip>(env.Payload);
            string trace = RpcCodec.TraceOf(env.OpId);

            int code = _assets.Equip(pid, req.InstanceId, trace);
            _assets.GetEquipSummary(pid, out int atk, out int def, out int mhp);

            return Ok(new ResEquip
            {
                Code = code,
                InstanceId = req.InstanceId,
                Attack = atk,
                Defense = def,
                MaxHp = mhp,
            });
        });

        _rpc.Register(RpcMethod.Unequip, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<ReqUnequip>(env.Payload);
            int code = _assets.Unequip(pid, req.Slot, RpcCodec.TraceOf(env.OpId));
            return Ok(new ResUnequip { Code = code, Slot = req.Slot });
        });

        _rpc.Register(RpcMethod.DestroyItem, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<ReqDestroyItem>(env.Payload);
            int code = _assets.Destroy(pid, req.InstanceId, req.Num, RpcCodec.TraceOf(env.OpId));
            return Ok(new ResDestroyItem { Code = code, InstanceId = req.InstanceId });
        });

        _rpc.Register(RpcMethod.SavePosition, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcSavePosReq>(env.Payload);
            _base.SavePosition(pid, req.MapId, req.X, req.Z);
            return Ok(new RpcAck());
        });

        _rpc.Register(RpcMethod.AddItem, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcAddItemReq>(env.Payload);
            string trace = RpcCodec.TraceOf(env.OpId);

            int code = _assets.AddItem(pid, req.Tid, req.Num,
                string.IsNullOrEmpty(req.Reason) ? "rpc_add" : req.Reason, trace);

            return Ok(new RpcAck { Code = code });
        });

        _rpc.Register(RpcMethod.AddCoin, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcAddCoinReq>(env.Payload);
            int code = _assets.AddCoin(pid, req.Delta,
                string.IsNullOrEmpty(req.Reason) ? "rpc_coin" : req.Reason, RpcCodec.TraceOf(env.OpId));

            var pd = _assets.Get(pid);
            if (pd != null) RankWriter.Publish(pid, pd.Name, pd.Level, pd.Coin);

            return Ok(new RpcAck { Code = code });
        });

        _rpc.Register(RpcMethod.GainExp, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcGainExpReq>(env.Payload);
            _base.GainExp(pid, req.Exp, req.Level);

            var pd = _assets.Get(pid);
            if (pd != null) RankWriter.Publish(pid, pd.Name, pd.Level, pd.Coin);

            return Ok(new RpcAck());
        });

        _rpc.Register(RpcMethod.EscrowItem, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<RpcEscrowReq>(env.Payload);

            int code = _assets.Escrow(pid, req.InstanceId, out int tid, out int num);
            return Ok(new RpcEscrowResp { Code = code, Tid = tid, Num = num });
        });

        _rpc.Register(RpcMethod.Offline, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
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

        // ---------------- P0：商店 ----------------
        _rpc.Register(RpcMethod.ShopList, _ => Ok(_shop.ToResShop()));

        _rpc.Register(RpcMethod.ShopBuy, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            string trace = RpcCodec.TraceOf(env.OpId);
            var req = RpcCodec.Deserialize<ReqShopBuy>(env.Payload);

            var entry = _shop.Find(req.Tid);
            if (entry == null) return Ok(new ResShopBuy { Code = ErrorCode.NotFound, Message = "商品不存在" });

            int buyNum = req.Num <= 0 ? 1 : Math.Min(req.Num, 99);
            long cost = (long)entry.Price * buyNum;
            int giveNum = entry.Num * buyNum;

            // ① 先扣钱（余额不足直接失败，不会出现"发了货没扣钱"）
            int r1 = _assets.AddCoin(pid, -cost, "shop_buy", trace);
            if (r1 != ErrorCode.Ok)
                return Ok(new ResShopBuy { Code = r1, Tid = req.Tid, Cost = cost, Message = "金币不足" });

            // ② 发货；失败必须退款（背包满不能吞金币）
            int r2 = _assets.AddItem(pid, entry.Tid, giveNum, "shop_buy", trace);
            if (r2 != ErrorCode.Ok)
            {
                _assets.AddCoin(pid, cost, "shop_refund", trace);
                return Ok(new ResShopBuy { Code = r2, Tid = req.Tid, Cost = cost, Message = "背包已满，已退款" });
            }

            var pd = _assets.Get(pid);
            return Ok(new ResShopBuy
            {
                Code = ErrorCode.Ok,
                Tid = entry.Tid,
                Num = giveNum,
                Cost = cost,
                Coin = pd?.Coin ?? 0,
            });
        });

        // ---------------- P0：装备强化 ----------------
        _rpc.Register(RpcMethod.EquipStrengthen, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            var req = RpcCodec.Deserialize<ReqEquipStrengthen>(env.Payload);

            int code = _assets.Strengthen(pid, req.InstanceId, out int level, out long cost);
            var pd = _assets.Get(pid);

            return Ok(new ResEquipStrengthen
            {
                Code = code,
                InstanceId = req.InstanceId,
                Strengthen = level,
                Cost = cost,
                Coin = pd?.Coin ?? 0,
                Message = code == ErrorCode.Ok ? "" : "强化失败",
            });
        });

        // ---------------- P0：签到 / 每日首登 ----------------
        _rpc.Register(RpcMethod.SignIn, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            string trace = RpcCodec.TraceOf(env.OpId);

            string month = DateTime.Now.ToString("yyyy-MM");
            string dayKey = "sign:" + DateTime.Now.ToString("yyyy-MM-dd");

            int mark = _store.TryMarkDaily(pid, dayKey);
            if (mark < 0)
                return Ok(new ResSignIn { Code = ErrorCode.SystemErr, Message = "签到暂不可用" });

            int days = _store.CountDaily(pid, "sign:" + month);

            if (mark == 0)
                return Ok(new ResSignIn { Code = ErrorCode.Ok, SignedDays = days, Message = "今天已经签过了" });

            const long coin = 200;
            const int tid = 5009, num = 1;

            _assets.AddCoin(pid, coin, "sign_in", trace);
            _assets.AddItem(pid, tid, num, "sign_in", trace);

            return Ok(new ResSignIn
            {
                Code = ErrorCode.Ok,
                SignedDays = days,
                RewardCoin = coin,
                RewardTid = tid,
                RewardNum = num,
            });
        });

        _rpc.Register(RpcMethod.DailyLogin, env =>
        {
            long pid = RpcCodec.PidOf(env.OpId);
            string trace = RpcCodec.TraceOf(env.OpId);

            string dayKey = "login:" + DateTime.Now.ToString("yyyy-MM-dd");

            int mark = _store.TryMarkDaily(pid, dayKey);
            if (mark < 0) return Ok(new ResDailyLogin { Code = ErrorCode.SystemErr, Message = "服务暂不可用" });
            if (mark == 0) return Ok(new ResDailyLogin { Code = ErrorCode.Ok, Granted = false, Message = "今天已领过" });

            const long coin = 100;
            _assets.AddCoin(pid, coin, "daily_login", trace);

            return Ok(new ResDailyLogin { Code = ErrorCode.Ok, Granted = true, RewardCoin = coin });
        });
    }

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}
