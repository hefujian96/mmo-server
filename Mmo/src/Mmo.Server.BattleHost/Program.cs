using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Redis;
using Mmo.Shared.Rpc;

namespace Mmo.Server.BattleHost;

/// <summary>Battle 进程：异步竞技场（7212）。</summary>
internal static class Program
{
    private const string DefaultCs =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;";

    private static BattleService _svc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7212;
        string cs = Environment.GetEnvironmentVariable("MMO_MYSQL") ?? DefaultCs;

        Log.Info("================ Battle 启动（异步竞技场）================");

        // 段位榜用 Redis（不可用时降级为"无排名"，不影响挑战）
        try
        {
            if (!RedisBus.Init(Environment.GetEnvironmentVariable("MMO_REDIS")))
                Log.Warn("[battle] Redis 不可用：段位榜降级（挑战/积分仍可用）");
        }
        catch (Exception ex) { Log.Warn($"[battle] Redis 初始化失败：{ex.Message}"); }

        try { _svc = new BattleService(cs, port); }
        catch (Exception ex)
        {
            Log.Error($"[battle] 初始化失败，拒绝启动：{ex.Message}");
            return 1;
        }

        _svc.Start();

        Log.Info($"[battle] 端口 {port}");
        Log.Info("================ 启动完成 ================");

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            while (true)
            {
                try { await System.Threading.Tasks.Task.Delay(10_000); } catch { break; }
                try { Log.Info($"[battle] {_svc.Stats}"); }
                catch (Exception ex) { Log.Warn($"[battle] stats failed: {ex.Message}"); }
            }
        });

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

    private static void Shutdown()
    {
        Log.Info("[battle] 正在关闭…");
        try { _svc?.Dispose(); } catch { }
        try { RedisBus.Shutdown(); } catch { }
        Log.Info("[battle] 关闭完成");
    }
}
