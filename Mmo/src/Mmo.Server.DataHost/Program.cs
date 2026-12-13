using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Mmo.Core.Diagnostics;
using Mmo.Server.Data;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Common;
using Mmo.Shared.Rpc;

namespace Mmo.Server.DataHost;

/// <summary>
/// Data 进程：**唯一直接写 MySQL 的进程**。
/// <para>
/// Base 只负责"攒批 + 背压 + 分级"，真正的 SQL 在这里执行。
/// 好处：数据库连接数集中可控；Base 挂了不影响其它服务写档；
/// 以后要换库/加分片只改这一个进程。
/// </para>
/// </summary>
internal static class Program
{
    private static MySqlDataWriter _writer;
    private static RpcServer _rpc;

    private static long _batches;
    private static long _rows;
    private static long _failed;

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        Log.MinLevel = LogLevel.Info;

        var baseDir = AppContext.BaseDirectory;
        var catalogPath = ServiceCatalog.FindDefault(baseDir);
        if (catalogPath != null) ServiceCatalog.LoadFromFile(catalogPath);

        int port = args.Length > 0 ? int.Parse(args[0]) : 7203;
        string cs = EnvConfig.MySql();

        Log.Info("================ Data 启动（写库）================");

        _rpc = new RpcServer("data", port);
        RegisterHandlers(_rpc, cs);
        _rpc.Start();

        Log.Info($"[data] 端口 {port}");

        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(10000).ConfigureAwait(false);
                Log.Info($"[data] batches={Interlocked.Read(ref _batches)} rows={Interlocked.Read(ref _rows)} failed={Interlocked.Read(ref _failed)}");
            }
        });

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

    // Each Data process owns one writer. The isolated capacity worker uses these same handlers.
    internal static void RegisterHandlers(RpcServer rpc, string cs)
    {
        _writer = new MySqlDataWriter(cs);
        rpc.Register(RpcMethod.DataWriteBatch, HandleWriteBatch);
        var orders = new RewardOrders(cs);
        rpc.Register(RpcMethod.DataReservePickup, async env =>
        {
            bool reserved = await orders.ReservePickupAsync(RpcCodec.PidOf(env.OpId), env.CommandId,
                RpcCodec.Deserialize<RpcGrantRewardReq>(env.Payload));
            return new RpcEnvelope { Code = reserved ? 0 : 409 };
        });
        rpc.Register(RpcMethod.DataAssetCommand, async env =>
        {
            var batch = RpcCodec.Deserialize<AssetBatchWire>(env.Payload);
            if (batch.Receipt == null || batch.Receipt.PlayerId != RpcCodec.PidOf(env.OpId)
                || batch.Receipt.CommandId != env.CommandId) return new RpcEnvelope { Code = 400 };
            var receipt = await _writer.SubmitAsync(batch);
            return new RpcEnvelope { Payload = RpcCodec.Serialize(receipt) };
        });
        rpc.Register(RpcMethod.DataSettleBatch, HandleWriteBatch);
    }

    private static void Shutdown()
    {
        Log.Info("[data] 正在关闭…");
        try { _rpc?.Dispose(); } catch { }
        try { _writer?.Dispose(); } catch { }
        Log.Info("[data] 关闭完成");
    }

    private static RpcEnvelope HandleWriteBatch(RpcEnvelope env)
    {
        try
        {
            var batch = RpcCodec.Deserialize<DataBatchWire>(env.Payload);
            var wires = batch?.Changes;

            if (wires == null || wires.Length == 0) return new RpcEnvelope { Code = 0 };

            var list = new List<DataChange>(wires.Length);
            for (int i = 0; i < wires.Length; i++)
            {
                var c = DataWireConvert.FromWire(wires[i]);
                if (c == null) return new RpcEnvelope { Code = 400, Error = "Unknown data change" };
                list.Add(c);
            }

            if (env.Method == (int)RpcMethod.DataSettleBatch && list[0].Kind != DataChangeKind.TradeSettlement)
                return new RpcEnvelope { Code = 400, Error = "Missing settlement" };
            int n = _writer.Write(list);

            Interlocked.Increment(ref _batches);
            Interlocked.Add(ref _rows, n);
            return new RpcEnvelope { Code = 0 };
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failed);
            Log.Error("[data] write batch failed", ex);
            return new RpcEnvelope { Code = 500, Error = ex.Message };
        }
    }
}
