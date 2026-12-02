using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Server.Global;
using Mmo.Shared.Rpc;

namespace Mmo.Server.ChatHost;

/// <summary>
/// Chat 进程（M5-3）：**频道 + 历史**。
/// <para>
/// 纯内存（消息不落库），进程重启即丢——这是有意的：
/// 聊天是"即时消费"的数据，不需要持久化和回档。
/// </para>
/// </summary>
internal static class Program
{
    private static GlobalService _svc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7206;

        Log.Info("================ Chat 启动（频道/历史）================");

        // Chat 不需要数据库连接
        _svc = new GlobalService("", centerPort: 0, tradePort: 0, chatPort: port, mode: GlobalMode.Chat);
        _svc.Start();

        Log.Info($"[chat] 端口 {port}");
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

    private static void Shutdown()
    {
        Log.Info("[chat] 正在关闭…");
        try { _svc?.Dispose(); } catch { }
        Log.Info("[chat] 关闭完成");
    }
}
