using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Server.Core.Auth;
using Mmo.Server.Core.Base;
using Mmo.Server.Core.Http;
using Mmo.Shared.Redis;
using Mmo.Shared.Rpc;

namespace Mmo.Server.LoginHost;

/// <summary>
/// 登录进程：**只做 HTTP 登录 / 发 token / 分配网关**。
/// <para>
/// 从网关进程里拆出来的理由：
/// ① 它独占一个 MySQL 连接池（50 个），而网关本身不需要数据库；
/// ② 开服登录风暴会和在线上玩家的连接处理抢线程池；
/// ③ 它是无状态的（`名字 → token`），可以独立水平扩展。
/// </para>
/// </summary>
internal static class Program
{
    private const string Secret = "mmo-dev-secret-change-me";

    private const string DefaultCs =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;Pooling=true;MinimumPoolSize=2;MaximumPoolSize=50;";

    private static LoginHttpServer _http;

    /// <summary>没有注册实例时的兜底网关地址（来自 services.json 或启动参数）。</summary>
    private static string _fallbackHost = "127.0.0.1";
    private static int _fallbackPort = 7001;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 8080;
        string cs = Environment.GetEnvironmentVariable("MMO_MYSQL") ?? DefaultCs;

        // 兜底网关地址：可用第二个参数覆盖（host:port），默认 127.0.0.1:7001
        if (args.Length > 1)
        {
            var parts = args[1].Split(':');
            if (parts.Length == 2 && int.TryParse(parts[1], out int gp))
            {
                _fallbackHost = parts[0];
                _fallbackPort = gp;
            }
        }

        // 登录链路是同步查库密集的，给足线程下限（同网关的理由）
        ThreadPool.GetMinThreads(out int minW, out int minIo);
        ThreadPool.SetMinThreads(Math.Max(minW, 200), Math.Max(minIo, 200));

        Log.Info("================ Login 启动（HTTP 登录）================");
        Log.Info($"[login] 兜底网关 {_fallbackHost}:{_fallbackPort}");

        // 只允许 MySQL：连不上直接失败退出，不做文件兜底
        IPlayerStore store;
        try
        {
            store = StoreFactory.Create(cs);
        }
        catch (Exception ex)
        {
            Log.Error($"[login] 存储初始化失败，拒绝启动：{ex.Message}");
            return 1;
        }

        using var _store = store;
        var tokens = new TokenService(Secret);

        // 服务发现：启动自检，Redis 必须可用
        RedisBus.RequireAvailable("login");

        _http = new LoginHttpServer(store, tokens, port, PickGateway);
        _http.Start();

        Log.Info($"[login] HTTP 端口 {port}");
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
        catch (PlatformNotSupportedException) { stop.Wait(); }

        return 0;
    }

    /// <summary>
    /// 每次 /enter 调用一次：从 Redis 选负载最低的网关；Redis 不可用/无实例时退回静态地址。
    /// <para>**注意是每次请求都选**，不是启动时定死——否则多网关就是摆设。</para>
    /// </summary>
    private static (string host, int port) PickGateway()
    {
        if (RedisServiceRegistry.TryResolve("gateway", out string host, out int port) && port > 0)
            return (host, port);

        return (_fallbackHost, _fallbackPort);
    }

    private static void Shutdown()
    {
        Log.Info("[login] 正在关闭…");
        try { _http?.Stop(); } catch { }
        try { RedisBus.Shutdown(); } catch { }
        Log.Info("[login] 关闭完成");
    }
}
