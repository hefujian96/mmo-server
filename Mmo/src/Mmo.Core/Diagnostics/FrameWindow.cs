using System;

namespace Mmo.Core.Diagnostics;

/// <summary>每条线路各自采样。覆盖 Pump + Tick，使用调度线程的分配量，不包含异步出口线程。</summary>
public sealed class FrameWindow
{
    // 1ms 向上取整。最后一桶表示超过 500ms。
    private readonly int[] _bins = new int[502];
    private int _count, _slow, _maxInbox;
    private long _allocated;

    public void Observe(TimeSpan duration, int queued, long allocated)
    {
        int bucket = (int)Math.Clamp(Math.Ceiling(duration.TotalMilliseconds), 0, _bins.Length - 1);
        lock (_bins)
        {
            _bins[bucket]++;
            _count++;
            if (duration > TimeSpan.FromMilliseconds(50)) _slow++;
            _maxInbox = Math.Max(_maxInbox, queued);
            _allocated += allocated;
        }
    }

    private string Percentile(int pct)
    {
        int sum = 0;
        for (int i = 0; i < _bins.Length - 1; i++)
        {
            sum += _bins[i];
            if (sum * 100L >= _count * (long)pct) return i.ToString();
        }
        return ">500";
    }

    public string ReadAndReset() => ReadAndReset(out _);

    public string ReadAndReset(out bool overloaded)
    {
        lock (_bins)
        {
            overloaded = (_count > 0 && _slow * 20L >= _count) ||
                _maxInbox >= Mmo.Core.Actor.SceneActor.InboxCapacity * 3 / 4;
            if (_count == 0) return "frames=0";
            string line = $"frames={_count} p95ms={Percentile(95)} p99ms={Percentile(99)} " +
                $"over50={_slow} slowPct={100.0 * _slow / _count:F2} inboxMax={_maxInbox} bytesPerFrame={_allocated / _count}";
            Array.Clear(_bins);
            _count = _slow = _maxInbox = 0;
            _allocated = 0;
            return line;
        }
    }
}
