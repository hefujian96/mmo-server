using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Server.Global;
using Mmo.Shared.Rpc;

namespace Mmo.Server.LineHost;

/// <summary>
/// Line 进程：**场景分片与线路由**（方案 B）。
/// <para>
/// 1 万 CCU 的单区 = 多个场景进程（每进程托管一张图/一条线）。
/// 网关进图前先来这里申请线路，拿到 (SceneKey, Host, Port) 后把该玩家的
/// 所有场景指令固定发到同一个地址；场景进程每 2 秒续约并上报人数。
/// </para>
/// </summary>
internal static class Program
{
    private static LineService _svc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7207;

        Log.Info("================ Line 启动（场景分片/线路由）================");

        _svc = new LineService(port);
        _svc.Start();

        Log.Info($"[line] 端口 {port}");
        Log.Info("================ 启动完成 ================");

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            while (true)
            {
                await System.Threading.Tasks.Task.Delay(10_000).ConfigureAwait(false);
                try { Log.Info($"[line] {_svc.Stats}"); }
                catch (Exception ex) { Log.Warn($"[line] stats failed: {ex.Message}"); }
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
        Log.Info("[line] 正在关闭…");
        try { _svc?.Dispose(); } catch { }
        Log.Info("[line] 关闭完成");
    }
}
