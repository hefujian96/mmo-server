using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Mmo.Core.Actor;

/// <summary>
/// 场景调度器：M 个 looper 线程轮转 N 个场景（N 远大于 M）。
/// <para>
/// 帧节奏用绝对时间推进，不用 Sleep(间隔)，避免漂移。
/// 一帧内某个场景抛异常只记录，不终止线程。
/// </para>
/// </summary>
public sealed class SceneScheduler : IDisposable
{
    private sealed class Looper
    {
        public Thread Thread;
        public readonly List<SceneActor> Scenes = new();
        public long NextFrameMs;
        public int PhaseMs;
        public volatile bool Running = true;
        public volatile bool Started;
        public bool Dedicated;
    }

    private readonly Looper[] _loopers;
    private readonly int _frameMs;
    private readonly bool _stagger;
    private bool _timerActive;
    private long _originMs;
    private volatile bool _disposed;

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint BeginPeriod(uint milliseconds);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint EndPeriod(uint milliseconds);

    private static long NextSlot(long origin, int phase, int period, long now)
    {
        long slot = origin + phase;
        if (slot < now) slot += ((now - slot + period - 1) / period) * period;
        return slot;
    }

    private void WaitUntil(long target)
    {
        while (!_disposed)
        {
            long ms = target - Timing.FrameClock.NowMs;
            if (ms <= 0) return;
            Thread.Sleep((int)Math.Min(50, ms));
        }
    }
    private volatile bool _started;

    public SceneScheduler(int looperCount, int targetFps, bool stagger = false)
    {
        if (looperCount <= 0) looperCount = 1;
        if (targetFps <= 0) targetFps = 20;

        _frameMs = Math.Max(1, 1000 / targetFps);
        _stagger = stagger && looperCount > 1;
        _loopers = new Looper[looperCount];
        for (int i = 0; i < looperCount; i++)
        {
            var looper = new Looper { PhaseMs = _stagger ? (int)((long)i * _frameMs / looperCount) : 0 };
            looper.Thread = new Thread(() => RunLoop(looper))
            {
                Name = $"looper-{i}",
                IsBackground = true,
            };

            // Linux 上 Thread.Priority 不生效（.NET 不映射到 nice），部分平台还会抛异常。
            // 所以：能设就设，设不上就忽略——不能因为优先级让服务起不来。
            try { looper.Thread.Priority = ThreadPriority.AboveNormal; }
            catch (PlatformNotSupportedException) { }
            catch (Exception) { }
            _loopers[i] = looper;
        }
    }

    public int LooperCount => _loopers.Length;

    /// <summary>实际启动的 looper 数（没有场景的 looper 不建线程）。</summary>
    public int ActiveLooperCount
    {
        get
        {
            int n = 0;
            for (int i = 0; i < _loopers.Length; i++)
                if (_loopers[i].Started) n++;
            return n;
        }
    }

    /// <summary>挂载场景：放到当前场景数最少的 looper。调度器已启动时按需拉起该 looper。</summary>
    public void Attach(SceneActor scene) => Attach(scene, false);

    /// <summary>先挂载独占线路。公共线路永远不会被挂到已独占的线程。</summary>
    public void Attach(SceneActor scene, bool dedicated)
    {
        Looper target;
        lock (_loopers)
        {
            target = _loopers.Where(l => !l.Dedicated && (!dedicated || l.Scenes.Count == 0))
                .MinBy(l => l.Scenes.Count);
            if (target == null) throw new InvalidOperationException("No scene looper available for requested isolation");
            target.Dedicated = dedicated;
            lock (target.Scenes) target.Scenes.Add(scene);
        }

        Diagnostics.Log.Info($"[sched] scene {scene.Id}({scene.Name}) → {target.Thread.Name} dedicated={dedicated}");

        if (_started) StartLooper(target);
    }

    public void Start()
    {
        if (_started || _disposed) return;
        if (_stagger)
        {
            // Windows 普通 Sleep 可能一次跨过相邻两条线的目标时刻，退出时归还计时请求。
            if (OperatingSystem.IsWindows()) _timerActive = BeginPeriod(1) == 0;
            _originMs = Timing.FrameClock.NowMs;
            Diagnostics.Log.Info($"[sched] stagger=on timer1ms={_timerActive} period={_frameMs} phases={string.Join(",", _loopers.Select(l => l.PhaseMs))}");
        }
        _started = true;

        foreach (var l in _loopers)
        {
            bool hasScene;
            lock (l.Scenes) hasScene = l.Scenes.Count > 0;
            if (hasScene) StartLooper(l);
        }
    }

    private void StartLooper(Looper looper)
    {
        lock (looper.Scenes)
        {
            if (looper.Started) return;
            looper.Started = true;
            looper.Thread.Start();
        }
    }

    private void RunLoop(Looper looper)
    {
        long first = Timing.FrameClock.NowMs;
        if (_stagger)
        {
            first = NextSlot(_originMs, looper.PhaseMs, _frameMs, first);
            WaitUntil(first);
        }
        looper.NextFrameMs = first + _frameMs;

        while (looper.Running && !_disposed)
        {
            long now = Timing.FrameClock.NowMs;

            // 每帧取一次快照，避免 Attach 时改集合
            SceneActor[] snapshot;
            try
            {
                lock (looper.Scenes) snapshot = looper.Scenes.ToArray();
            }
            catch (Exception ex)
            {
                Diagnostics.Log.Error("[sched] snapshot failed", ex);
                Thread.Sleep(_frameMs);
                continue;
            }

            // 没有场景：整帧休眠，不空转、不自旋
            if (snapshot.Length == 0)
            {
                Thread.Sleep(_frameMs);
                looper.NextFrameMs = Timing.FrameClock.NowMs + _frameMs;
                continue;
            }

            long frameStart = Timing.FrameClock.NowMs;
            int openScenes = 0;

            foreach (var scene in snapshot)
            {
                if (scene.Closed) continue;
                openScenes++;

                long t0 = Timing.FrameClock.NowMs;
                int queued = scene.InboxDepth;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    scene.Pump();
                    scene.Tick(now);
                }
                catch (Exception ex)
                {
                    // 关键：一帧异常绝不能让线程死掉
                    Diagnostics.Metrics.RecordSceneException(scene.Id);
                    Diagnostics.Log.Error($"[{scene.Name}] tick failed", ex);
                }

                scene.Performance.Observe(System.Diagnostics.Stopwatch.GetElapsedTime(started), queued,
                    GC.GetAllocatedBytesForCurrentThread() - bytes);
                Diagnostics.Metrics.FrameCost(scene.Id, Timing.FrameClock.NowMs - t0);
            }

            // 所有场景都已关闭：同样整帧休眠
            if (openScenes == 0)
            {
                Thread.Sleep(_frameMs);
                looper.NextFrameMs = Timing.FrameClock.NowMs + _frameMs;
                continue;
            }

            Diagnostics.Metrics.LooperFrame(looper.Thread.Name, Timing.FrameClock.NowMs - frameStart);

            // 绝对时间推进
            long wait = looper.NextFrameMs - Timing.FrameClock.NowMs;
            if (_stagger) WaitUntil(looper.NextFrameMs);
            else if (wait > 0)
            {
                // Thread.Sleep 精度约 15ms，剩余时间用自旋补齐
                if (wait > 16) Thread.Sleep((int)(wait - 15));
                var spin = new SpinWait();
                while (Timing.FrameClock.NowMs < looper.NextFrameMs) spin.SpinOnce();
            }

            looper.NextFrameMs += _frameMs;

            // 严重滞后（进程被挂起等）则重置，不追帧
            if (Timing.FrameClock.NowMs > looper.NextFrameMs + _frameMs * 5)
                looper.NextFrameMs = (_stagger
                    ? NextSlot(_originMs, looper.PhaseMs, _frameMs, Timing.FrameClock.NowMs)
                    : Timing.FrameClock.NowMs) + _frameMs;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var l in _loopers)
        {
            l.Running = false;
            if (l.Started)
            {
                try { l.Thread.Join(2000); } catch { }
            }
        }
        if (_timerActive)
        {
            EndPeriod(1);
            _timerActive = false;
        }
    }

    /// <summary>当前各 looper 上的场景数，用于诊断。</summary>
    public string Describe()
        => string.Join("  ", _loopers.Select(l => $"{l.Thread.Name}={(l.Started ? l.Scenes.Count : -1)}"));

    /// <summary>返回所有已关闭场景数量（诊断用）。</summary>
    public int CountClosed()
    {
        int n = 0;
        foreach (var l in _loopers)
        {
            lock (l.Scenes)
                foreach (var s in l.Scenes) if (s.Closed) n++;
        }
        return n;
    }
}
