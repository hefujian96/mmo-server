using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Server.Global;
using Mmo.Shared.Rpc;

namespace Mmo.Server.CenterHost;

/// <summary>
/// Center 进程：**公会 / 好友 / 排行**。
/// <para>不承载拍卖、邮件、聊天——那些是 Trade / Chat 进程的事。</para>
/// </summary>
internal static class Program
{
    private const string DefaultCs =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;";

    private static CenterService _svc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7204;
        string cs = Environment.GetEnvironmentVariable("MMO_MYSQL") ?? DefaultCs;

        Log.Info("================ Center 启动（公会/好友/排行）================");

        _svc = new CenterService(cs, port);
        _svc.Start();

        Log.Info($"[center] 端口 {port}");
        Log.Info("================ 启动完成 ================");

        // 周期监控：Center 之前完全没有运行时指标，出问题只能看 CPU
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { await Task.Delay(10_000); } catch { break; }
                try { Log.Info($"[center] {_svc.Stats}"); }
                catch (Exception ex) { Log.Warn($"[center] stats failed: {ex.Message}"); }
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
        Log.Info("[center] 正在关闭…");
        try { _svc?.Dispose(); } catch { }
        Log.Info("[center] 关闭完成");
    }
}
