using System;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Server.Global;
using Mmo.Shared.Rpc;

namespace Mmo.Server.TradeHost;

/// <summary>
/// Trade 进程（M5-3）：**拍卖行 + 邮件**。
/// <para>
/// 托管语义：卖家上架时网关已让 Base 扣走物品；成交后
/// 给卖家寄钱（扣 5% 税）、给买家寄物品；下架则把物品寄回卖家。
/// </para>
/// </summary>
internal static class Program
{
    private const string DefaultCs =
        "Server=127.0.0.1;Port=3306;User ID=root;Password=123456;Database=mmo;" +
        "SslMode=None;AllowPublicKeyRetrieval=True;";

    private static GlobalService _svc;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7205;
        string cs = Environment.GetEnvironmentVariable("MMO_MYSQL") ?? DefaultCs;

        Log.Info("================ Trade 启动（拍卖/邮件）================");

        _svc = new GlobalService(cs, centerPort: 0, tradePort: port, chatPort: 0, mode: GlobalMode.Trade);
        _svc.Start();

        Log.Info($"[trade] 端口 {port}");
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
        Log.Info("[trade] 正在关闭…");
        try { _svc?.Dispose(); } catch { }
        Log.Info("[trade] 关闭完成");
    }
}
