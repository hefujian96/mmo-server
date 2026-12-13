using System.Collections.Generic;

namespace Mmo.Server.Global;

/// <summary>由 Line 的共享 RPC 车道独占。确认进场后等下一份人数报告再释放名额。</summary>
public sealed class LineReservations
{
    public const long LifetimeMs = 8000;
    private readonly record struct Seat(long PlayerId, long Epoch);
    private readonly Dictionary<Seat, long> _active = new();
    private readonly Queue<(Seat seat, long deadline)> _timeouts = new();
    private readonly HashSet<Seat> _arrived = new();

    public int Pending(long now)
    {
        while (_timeouts.TryPeek(out var entry) && entry.deadline <= now)
        {
            _timeouts.Dequeue();
            if (_active.TryGetValue(entry.seat, out var expiry) && expiry == entry.deadline)
            {
                _active.Remove(entry.seat);
                _arrived.Remove(entry.seat);
            }
        }
        return _active.Count;
    }

    public bool Contains(long pid, long epoch) => _active.ContainsKey(new Seat(pid, epoch));

    public void Reserve(long pid, long epoch, long now)
    {
        var seat = new Seat(pid, epoch);
        if (_active.TryAdd(seat, now + LifetimeMs)) _timeouts.Enqueue((seat, now + LifetimeMs));
    }

    public void Complete(long pid, long epoch, bool entered)
    {
        var seat = new Seat(pid, epoch);
        if (!_active.ContainsKey(seat)) return;
        if (entered) _arrived.Add(seat);
        else if (!_arrived.Contains(seat)) _active.Remove(seat);
    }

    public void Report(long now)
    {
        foreach (var seat in _arrived) _active.Remove(seat);
        _arrived.Clear();
        Pending(now);
    }
}
