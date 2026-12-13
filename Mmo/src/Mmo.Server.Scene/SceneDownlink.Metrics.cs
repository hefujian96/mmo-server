using System.Diagnostics;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Scene;

public sealed partial class SceneDownlink
{
    private long _prevBeforeDrop, _prevDrop, _rpcFailed, _rpcUnknown, _gatewayRejected, _gatewayStale, _gatewayErrors;

    private void FailedPush(GatewayPushItem[] items, int code, bool writeAttempted)
    {
        if (code == 413) Interlocked.Increment(ref _payloadRejected);
        if (writeAttempted && code is (502 or 504 or 500)) Interlocked.Add(ref _rpcUnknown, items.Length);
        else Interlocked.Add(ref _rpcFailed, items.Length);
        Interlocked.Add(ref _dropped, items.Length);
        foreach (var item in items)
        {
            Interlocked.Increment(ref StatOf(item.MsgId).Dropped);
            if (Msg.IsDiscardableDownlink(item.MsgId)) continue;
            Interlocked.Increment(ref _criticalDropped);
            RequestRecovery(item.PlayerId, item.SessionEpoch);
        }
    }

    internal void ApplyReceipt(GatewayPushItem[] items, RpcEnvelope ack, bool writeAttempted)
    {
        if (ack.Code != 0)
        {
            FailedPush(items, ack.Code, writeAttempted);
            return;
        }
        if (ack.PushStale < 0 || ack.PushRejected < 0 || ack.PushCritical < 0 || ack.PushFaults < 0 ||
            (long)ack.PushStale + ack.PushRejected > items.Length ||
            ack.PushCritical > ack.PushRejected || ack.PushFaults > ack.PushRejected)
        {
            FailedPush(items, 502, true);
            return;
        }
        int missed = ack.PushStale + ack.PushRejected;
        Interlocked.Add(ref _gatewayStale, ack.PushStale);
        Interlocked.Add(ref _gatewayRejected, ack.PushRejected);
        Interlocked.Add(ref _gatewayErrors, ack.PushFaults);
        Interlocked.Add(ref _criticalDropped, ack.PushCritical);
        Interlocked.Add(ref _dropped, missed);
        Interlocked.Increment(ref _sentBatches);
        Interlocked.Add(ref _sentItems, items.Length - missed);
    }

    // 每个采样点交换各桶计数，展示自上次读取以来的 P99 桶上界。最后一桶表示溢出。
    private sealed class WindowLatency
    {
        private static readonly int[] BoundsUs = { 10, 25, 50, 100, 250, 500, 1000, 2000, 4000, 8000,
            16000, 32000, 50000, 64000, 128000, 256000, 512000, 1000000, 3000000, int.MaxValue };
        private readonly long[] _counts = new long[BoundsUs.Length];

        public void Observe(long ticks)
        {
            long us = (Math.Max(0, ticks) * 1_000_000L + Stopwatch.Frequency - 1) / Stopwatch.Frequency;
            ObserveUs(us);
        }

        public void ObserveUs(long us)
        {
            int i = 0;
            while (i < _counts.Length - 1 && us > BoundsUs[i]) i++;
            Interlocked.Increment(ref _counts[i]);
        }

        public string P99()
        {
            Span<long> buckets = stackalloc long[BoundsUs.Length];
            long total = 0;
            for (int i = 0; i < buckets.Length; i++)
                total += buckets[i] = Interlocked.Exchange(ref _counts[i], 0);
            if (total == 0) return "0";
            long goal = (total * 99 + 99) / 100;
            for (int i = 0; i < buckets.Length - 1; i++)
                if ((goal -= buckets[i]) <= 0) return BoundsUs[i].ToString();
            return ">3000000";
        }
    }
}
