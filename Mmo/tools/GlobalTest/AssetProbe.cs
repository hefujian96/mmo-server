using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Tools.GlobalTest;

/// <summary>在同一角色、同一 Base 连接上比较空包和满包的金币命令往返延迟。</summary>
internal static class AssetProbe
{
    public static async Task<int> RunAsync(RpcClient client, long pid)
    {
        const int samples = 256;
        async Task<RpcEnvelope> Send(RpcMethod method, IMessage req)
        {
            var result = await client.CallAsync(method, req,
                opId: RpcCodec.MakeOpId(pid, 0, Guid.NewGuid().ToString("N")));
            if (result.Code != 0) throw new InvalidOperationException($"RPC {method} failed: {result.Code}");
            return result;
        }
        async Task<ResBackpack> Bag() => RpcCodec.Deserialize<ResBackpack>(
            (await Send(RpcMethod.Backpack, new ReqPullBackpack())).Payload);

        var coin = new RpcAddCoinReq { Delta = 1, Reason = "asset_probe" };
        async Task<double> Measure()
        {
            var elapsed = new double[samples];
            for (int i = -16; i < samples; i++)
            {
                long start = Stopwatch.GetTimestamp();
                var result = await Send(RpcMethod.AddCoin, coin);
                if (i >= 0) elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (RpcCodec.Deserialize<RpcAck>(result.Payload).Code != 0)
                    throw new InvalidOperationException("Coin command rejected");
            }
            Array.Sort(elapsed);
            return elapsed[(int)Math.Ceiling(samples * 0.99) - 1];
        }

        var before = await Bag();
        if (before.Items?.Length > 0 || before.Capacity <= 0 || before.Capacity > 500)
            throw new InvalidOperationException("Expected an empty test bag");
        double empty = await Measure();
        for (int i = 0; i < before.Capacity; i++)
        {
            var add = await Send(RpcMethod.AddItem, new RpcAddItemReq { Tid = 5004, Num = 1, Reason = "asset_probe" });
            if (RpcCodec.Deserialize<RpcAck>(add.Payload).Code != 0) throw new InvalidOperationException("Bag setup failed");
        }
        if ((await Bag()).Items?.Length != before.Capacity) throw new InvalidOperationException("Bag not full");
        double full = await Measure();
        var final = await Bag();
        if (final.Coin != before.Coin + 2 * (samples + 16) || final.Items?.Length != before.Capacity)
            throw new InvalidOperationException("Asset probe balance or inventory mismatch");
        Console.WriteLine($"ASSET samples={samples} capacity={before.Capacity} emptyP99Ms={empty:F3} fullP99Ms={full:F3}");
        return 0;
    }
}
