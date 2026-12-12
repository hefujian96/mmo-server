using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Rpc;

namespace Mmo.Server.DungeonHost;

/// <summary>Dungeon 进程：副本实例分配 + 日限 + 结算（7213）。</summary>
internal static class Program
{
    private const string DefaultCs =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;";

    private static DungeonService _svc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7213;
        string cs = Environment.GetEnvironmentVariable("MMO_MYSQL") ?? DefaultCs;

        Log.Info("================ Dungeon 启动（副本）================");

        var cfg = DungeonConfig.Load(baseDir);

        try { _svc = new DungeonService(cs, port, cfg); }
        catch (Exception ex)
        {
            Log.Error($"[dungeon] 初始化失败，拒绝启动：{ex.Message}");
            return 1;
        }

        _svc.Start();

        Log.Info($"[dungeon] 端口 {port}");
        Log.Info("================ 启动完成 ================");

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            while (true)
            {
                try { await System.Threading.Tasks.Task.Delay(10_000); } catch { break; }
                try { Log.Info($"[dungeon] {_svc.Stats}"); }
                catch (Exception ex) { Log.Warn($"[dungeon] stats failed: {ex.Message}"); }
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
        Log.Info("[dungeon] 正在关闭…");
        try { _svc?.Dispose(); } catch { }
        Log.Info("[dungeon] 关闭完成");
    }
}
