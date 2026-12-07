using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Mmo.Core.Timing;

/// <summary>单调递增的高精度时钟（毫秒）。</summary>
public static class FrameClock
{
    private static readonly Stopwatch Sw = Stopwatch.StartNew();
    public static long NowMs => Sw.ElapsedMilliseconds;
}

public enum TimerKind : byte
{
    None = 0,
    CastEnd = 1,
    CooldownEnd = 2,
    AuraExpire = 3,
    Respawn = 4,
    Custom = 100,
}

public struct TimerEntry
{
    public long DeadlineFrame;
    public long Handle;
    public long OwnerId;
    public int Generation;
    public TimerKind Kind;
    public int Payload;

    public override string ToString()
        => $"h={Handle} due={DeadlineFrame} owner={OwnerId}/{Generation} kind={Kind}";
}

/// <summary>
/// 场景内定时器堆：最小堆 + 惰性取消。
/// <para>
/// 单场景典型 8,000~20,000 个定时器，禁用 BCL Timer。
/// 新增 O(log n)，取消 O(1)（只打标记），到期检查 O(1)。
/// </para>
/// </summary>
public sealed class TimerHeap
{
    private readonly List<TimerEntry> _heap = new(256);
    private readonly HashSet<long> _cancelled = new();
    private long _nextHandle = 1;

    public int Count => _heap.Count;
    public int CancelledCount => _cancelled.Count;

    /// <summary>在 currentFrame + delayFrames 之后触发。返回句柄。</summary>
    public long Schedule(long currentFrame, long delayFrames,
                         long ownerId, int generation,
                         TimerKind kind, int payload = 0)
    {
        var entry = new TimerEntry
        {
            DeadlineFrame = currentFrame + Math.Max(1, delayFrames),
            Handle = _nextHandle++,
            OwnerId = ownerId,
            Generation = generation,
            Kind = kind,
            Payload = payload,
        };
        Push(entry);
        return entry.Handle;
    }

    /// <summary>取消。O(1)，到期弹出时跳过。</summary>
    public void Cancel(long handle)
    {
        if (handle > 0) _cancelled.Add(handle);
    }

    /// <summary>取出所有到期的定时器，写入 output。调用方负责过滤失效的 owner。</summary>
    public void Collect(long currentFrame, List<TimerEntry> output)
    {
        output.Clear();
        while (_heap.Count > 0 && _heap[0].DeadlineFrame <= currentFrame)
        {
            var top = _heap[0];
            Pop();
            if (_cancelled.Remove(top.Handle)) continue;
            output.Add(top);
        }

        // 注意：**不能清空** _cancelled 来"清理"。
        // 清空会让还没到期的已取消定时器"复活"并照常触发
        // （例如 PushbackCast 取消旧读条后，旧 timer 复活会提前完成读条）。
        // 这里的集合只保存"已取消但还没到期"的句柄，弹出时自然移除，规模有上限；
        // 真涨到离谱说明有泄漏，只告警不动数据。
        if (_cancelled.Count > 200_000)
            Diagnostics.Log.Warn($"[timer] 取消标记异常增长 {_cancelled.Count} 条，疑似句柄泄漏");
    }

    // ---------------- heap internals ----------------

    private void Push(in TimerEntry e)
    {
        _heap.Add(e);
        int i = _heap.Count - 1;
        while (i > 0)
        {
            int parent = (i - 1) >> 1;
            if (_heap[parent].DeadlineFrame <= _heap[i].DeadlineFrame) break;
            (_heap[parent], _heap[i]) = (_heap[i], _heap[parent]);
            i = parent;
        }
    }

    private void Pop()
    {
        int last = _heap.Count - 1;
        _heap[0] = _heap[last];
        _heap.RemoveAt(last);
        if (_heap.Count == 0) return;

        int i = 0;
        while (true)
        {
            int l = i * 2 + 1, r = l + 1, min = i;
            if (l < _heap.Count && _heap[l].DeadlineFrame < _heap[min].DeadlineFrame) min = l;
            if (r < _heap.Count && _heap[r].DeadlineFrame < _heap[min].DeadlineFrame) min = r;
            if (min == i) break;
            (_heap[min], _heap[i]) = (_heap[i], _heap[min]);
            i = min;
        }
    }
}
