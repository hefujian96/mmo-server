using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Mmo.Core.Diagnostics;

/// <summary>
/// 轻量指标收集。所有计数用 Interlocked，可跨线程安全调用。
/// 热路径只做加法，不做字符串拼接。
/// </summary>
public static class Metrics
{
    // ---------------- 网关 ----------------
    public static long ConnOpened;
    public static long ConnClosed;
    public static long FramesIn;
    public static long FramesOut;
    public static long FramesDropped;
    public static long DecodeError;
    public static long RateLimited;

    // ---------------- 会话 ----------------
    public static long AuthOk;
    public static long AuthFail;
    public static long Kicked;

    // ---------------- 场景 ----------------
    public static long SceneException;
    public static long SceneMessageError;
    public static long MoveRejected;
    public static long AoiCellChanged;
    public static long BroadcastFrames;

    // ---------------- 存储 ----------------
    public static long StoreSave;
    public static long StoreFail;

    // ---------------- 分配来源（按线程） ----------------
    /// <summary>
    /// 各线程的累计分配字节数。用 <c>GC.GetAllocatedBytesForCurrentThread</c> 采集，
    /// 用于回答"GC 压力到底是场景线程编码、flusher 切批、还是 RPC 序列化造成的"。
    /// </summary>
    public static long AllocSceneThread;
    public static long AllocFlusherThread;
    public static long AllocSenderThread;

    // ---------------- 进图顺序保证 ----------------
    /// <summary>因"进图中"被暂存的场景下行帧数（保证 ResEnterScene 先到）。</summary>
    public static long EnterBuffered, EnterFlushFailed, EnterFlushCritical;

    public static void EnterBufferedInc() => Interlocked.Increment(ref EnterBuffered);

    // ---------------- 场景邮箱 ----------------
    /// <summary>场景邮箱满导致的消息丢弃数（见 SceneActor.InboxCapacity）。</summary>
    public static long InboxDropped;

    public static long InboxDrop() => Interlocked.Increment(ref InboxDropped);

    // ---------------- 帧耗时 ----------------
    private static long _costTicks;
    private static long _costCount;
    private static long _costMaxTicks;

    /// <summary>[0]=累计 ticks，[1]=次数。用数组才能对元素做 Interlocked。</summary>
    private static readonly ConcurrentDictionary<int, long[]> SceneCost = new();
    private static readonly ConcurrentDictionary<string, long[]> LooperCost = new();

    public static void ConnOpen() => Interlocked.Increment(ref ConnOpened);
    public static void ConnClose() => Interlocked.Increment(ref ConnClosed);
    public static void FrameIn() => Interlocked.Increment(ref FramesIn);
    public static void FrameOut() => Interlocked.Increment(ref FramesOut);
    public static void FrameDrop() => Interlocked.Increment(ref FramesDropped);
    public static void DecodeErr() => Interlocked.Increment(ref DecodeError);
    public static void RateLimit() => Interlocked.Increment(ref RateLimited);

    public static void RecordSceneException(int sceneId) => Interlocked.Increment(ref SceneException);
    public static void RecordSceneMessageError(int sceneId) => Interlocked.Increment(ref SceneMessageError);

    public static void MoveReject() => Interlocked.Increment(ref MoveRejected);
    public static void AoiCross() => Interlocked.Increment(ref AoiCellChanged);
    public static void Broadcast() => Interlocked.Increment(ref BroadcastFrames);

    public static void FrameCost(int sceneId, long ms)
    {
        long ticks = ms * Stopwatch.Frequency / 1000;

        Interlocked.Add(ref _costTicks, ticks);
        Interlocked.Increment(ref _costCount);

        var arr = SceneCost.GetOrAdd(sceneId, static _ => new long[2]);
        Interlocked.Add(ref arr[0], ticks);
        Interlocked.Increment(ref arr[1]);

        long cur;
        while (ticks > (cur = Interlocked.Read(ref _costMaxTicks)))
        {
            if (Interlocked.CompareExchange(ref _costMaxTicks, ticks, cur) == cur) break;
        }
    }

    public static void LooperFrame(string name, long ms)
    {
        long ticks = ms * Stopwatch.Frequency / 1000;
        var arr = LooperCost.GetOrAdd(name, static _ => new long[2]);
        Interlocked.Add(ref arr[0], ticks);
        Interlocked.Increment(ref arr[1]);
    }

    private static double ToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    // 窗口快照：frame avg 之前是"自启动以来累计平均"，会把当前超载值稀释（1200 人显示 23ms，实际 51ms）
    private static long _prevCostCount;
    private static long _prevCostTicks;
    private static long _prevWallTicks = Stopwatch.GetTimestamp();

    public static string Snapshot()
    {
        long cnt = Interlocked.Read(ref _costCount);
        long ticksNow = Interlocked.Read(ref _costTicks);
        long wallNow = Stopwatch.GetTimestamp();

        long dCount = cnt - _prevCostCount;
        long dTicks = ticksNow - _prevCostTicks;
        double winSec = (wallNow - _prevWallTicks) / (double)Stopwatch.Frequency;

        _prevCostCount = cnt;
        _prevCostTicks = ticksNow;
        _prevWallTicks = wallNow;

        double avg = dCount == 0 ? 0 : ToMs(dTicks) / dCount;
        double fps = winSec > 0 ? dCount / winSec : 0;
        double max = ToMs(Interlocked.Read(ref _costMaxTicks));

        var sb = new StringBuilder(256);
        sb.Append($"conn={ConnOpened}/{ConnClosed} in={FramesIn} out={FramesOut} ");
        sb.Append($"drop={FramesDropped} decErr={DecodeError} rate={RateLimited} ");
        sb.Append($"auth={AuthOk}/{AuthFail} kick={Kicked} ");
        sb.Append($"moveRej={MoveRejected} aoiCross={AoiCellChanged} bcast={BroadcastFrames} ");
        sb.Append($"inboxDrop={Interlocked.Read(ref InboxDropped)} enterBuf={Interlocked.Read(ref EnterBuffered)} ");
        sb.Append($"enterFlushFailed={Interlocked.Read(ref EnterFlushFailed)} enterFlushCritical={Interlocked.Read(ref EnterFlushCritical)} ");
        sb.Append($"sceneErr={SceneException}/{SceneMessageError} ");
        sb.Append($"save={StoreSave}/{StoreFail} ");
        sb.Append($"frame avg={avg:F2}ms fps={fps:F1} max={max:F2}ms");
        return sb.ToString();
    }

    public static string SceneSnapshot()
    {
        var sb = new StringBuilder(256);
        foreach (var kv in SceneCost)
        {
            long c = Math.Max(1, kv.Value[1]);
            sb.Append($"s{kv.Key}={ToMs(kv.Value[0]) / c:F2}ms ");
        }
        foreach (var kv in LooperCost)
        {
            long c = Math.Max(1, kv.Value[1]);
            sb.Append($"{kv.Key}={ToMs(kv.Value[0]) / c:F2}ms ");
        }
        return sb.ToString();
    }

    public static void ResetMax() => Interlocked.Exchange(ref _costMaxTicks, 0);
}
