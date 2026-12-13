using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Server.Global;
using Mmo.Shared.Rpc;

namespace Mmo.Server.ChatHost;

/// <summary>
/// Chat 进程：**频道 + 路由 + 投递**。
/// <para>
/// 纯内存（消息不落库），进程重启即丢——这是有意的：
/// 聊天是"即时消费"的数据，不需要持久化和回档。
/// </para>
/// <para>
/// 投递拓扑：世界/场景只发"频道事件"给各网关、由网关本地 fan-out；
/// 公会/私聊按目标 pid 定向。详见 docs/聊天系统升级方案.md。
/// </para>
/// </summary>
internal static class Program
{
    private static ChatService _svc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7206;

        Log.Info("================ Chat 启动（频道/路由/投递）================");

        // Chat 不需要数据库连接：消息纯内存，公会成员由 Center 同步。
        var cfg = ChatConfig.Load(baseDir);
        _svc = new ChatService(port, cfg);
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
