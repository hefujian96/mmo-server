using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Rpc;

namespace Mmo.Server.ActivityHost;

/// <summary>
/// Activity 进程：**活动 / 每日 / 赛季**。
/// <para>
/// 从 Base 拆出来的第一个"非数据类"服务：定时批处理 + 每日重置 + 跨服务编排（发奖走 Base、通知走 Chat）。
/// 状态全在 DB（player_daily）与配置文件里，无内存状态机，可随便重启。
/// </para>
/// </summary>
internal static class Program
{
    private const string DefaultCs =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;";

    private static ActivityService _svc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7209;
        string cs = Environment.GetEnvironmentVariable("MMO_MYSQL") ?? DefaultCs;

        Log.Info("================ Activity 启动（活动/每日/赛季）================");

        var cfg = ActivityConfig.Load(baseDir);

        try
        {
            _svc = new ActivityService(cs, port, cfg);
        }
        catch (Exception ex)
        {
            Log.Error($"[activity] 存储初始化失败，拒绝启动：{ex.Message}");
            return 1;
        }

        _svc.Start();

        Log.Info($"[activity] 端口 {port}");
        Log.Info("================ 启动完成 ================");

        // 周期监控
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            while (true)
            {
                try { await System.Threading.Tasks.Task.Delay(10_000); } catch { break; }
                try { Log.Info($"[activity] {_svc.Stats}"); }
                catch (Exception ex) { Log.Warn($"[activity] stats failed: {ex.Message}"); }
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
        Log.Info("[activity] 正在关闭…");
        try { _svc?.Dispose(); } catch { }
        Log.Info("[activity] 关闭完成");
    }
}
