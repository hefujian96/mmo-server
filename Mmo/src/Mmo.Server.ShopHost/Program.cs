using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Rpc;

namespace Mmo.Server.ShopHost;

/// <summary>
/// Shop 进程：**商城 / 限购 / 订单**（7209 Activity / 7210 Shop）。
/// </summary>
internal static class Program
{
    private const string DefaultCs =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;";

    private static ShopService _svc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7210;
        string cs = Environment.GetEnvironmentVariable("MMO_MYSQL") ?? DefaultCs;

        Log.Info("================ Shop 启动（商城/限购/订单）================");

        var cfg = ShopConfig.Load(baseDir);

        try
        {
            _svc = new ShopService(cs, port, cfg);
        }
        catch (Exception ex)
        {
            Log.Error($"[shop] 初始化失败，拒绝启动：{ex.Message}");
            return 1;
        }

        _svc.Start();

        Log.Info($"[shop] 端口 {port}");
        Log.Info("================ 启动完成 ================");

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            while (true)
            {
                try { await System.Threading.Tasks.Task.Delay(10_000); } catch { break; }
                try { Log.Info($"[shop] {_svc.Stats}"); }
                catch (Exception ex) { Log.Warn($"[shop] stats failed: {ex.Message}"); }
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
        Log.Info("[shop] 正在关闭…");
        try { _svc?.Dispose(); } catch { }
        Log.Info("[shop] 关闭完成");
    }
}
