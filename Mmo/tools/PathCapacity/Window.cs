using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

// Each sequence is unique for a stage. The peer and driver use the same machine's Stopwatch.
internal sealed class Window
{
    public const int Players = 5000, Batch = 144;
    const int Shift = 25;
    public readonly int Stage, Rate, Count, Chunk, Seconds;
    public readonly long Start;
    readonly int[] us;
    public static readonly bool Ordered = Environment.GetEnvironmentVariable("MMO_PATH_CHECK_ORDER") == "1";
    private readonly int[] _lastByPlayer = Ordered ? new int[Players+1] : null;
    public int Received, Invalid, OrderErrors;
    // 检查顺序时每个生产者只写自己的玩家，避免把并发发压顺序误判为服务乱序。
    private int Target(int n) => Ordered
        ? 1 + (n / Chunk % 4) * (Players / 4) + (int)(n * 7919L % (Players / 4))
        : Player(n);
    long last;
    public Window(int stage, int rate, int seconds, int chunk, long start, bool measure = true)
    {
        Stage = stage;
        Rate = rate;
        Seconds = seconds;
        Start = start;
        Chunk = chunk;
        Count = rate * seconds;
        if (stage is < 1 or > 62 || Count is < 1 or >= (1 << Shift) || rate % chunk != 0 && chunk != Batch)
            throw new ArgumentException("invalid window");
        us = measure ? new int[Count] : Array.Empty<int>();
    }

    public long Due(int n) => Start + (long)(n / Chunk * Chunk) * Stopwatch.Frequency / Rate;
    public long End => Start + Seconds * Stopwatch.Frequency;
    public double Duration => Math.Max(Seconds, (last - Start) / (double)Stopwatch.Frequency);
    public static int Player(int n) => 1 + (int)(n * 7919L % Players);
    public int Id(int n) => (Stage << Shift) | n;

    // Based on the message sizes sampled just before congestion. The payload is opaque on both paths.
    public static (uint Type, int Size) Shape(int n) => ((n * 37L + n / Players) % 100) switch
    {
        < 53 => (Msg.ResEntityStates, 222),
        < 73 => (Msg.ResCombatBatch, 53),
        < 82 => (Msg.ResEntityEnter, 44),
        < 90 => (Msg.ResEntityLeave, 4),
        < 97 => (Msg.ResMoveTo, 15),
        < 99 => (Msg.ResCast, 6),
        _ => (Msg.ResSyncStatus, 19)
    };
    public GatewayPushItem Item(int n)
    {
        var (type, size) = Shape(n);
        var bytes = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, Id(n));
        return new GatewayPushItem { PlayerId = Target(n), MsgId = type, Body = bytes, BodyLen = size, SessionEpoch = 1 };
    }

    public void Observe(int id, long pid, uint type, int len, long now)
    {
        int n = id & ((1 << Shift) - 1);
        if ((id >> Shift) != Stage || n >= Count || (len > 0 ? Target(n) : Player(n)) != pid ||
            (len > 0 && Shape(n) != (type, len)) || now < Due(n))
        {
            Interlocked.Increment(ref Invalid);
            return;
        }
        if (Ordered && len > 0 && Interlocked.Exchange(ref _lastByPlayer[(int)pid], n+1) >= n+1)
            Interlocked.Increment(ref OrderErrors);
        int cost = (int)((now - Due(n)) * 1_000_000L / Stopwatch.Frequency) + 1;
        if (Interlocked.CompareExchange(ref us[n], cost, 0) != 0)
        {
            Interlocked.Increment(ref Invalid);
            return;
        }
        long previous;
        while (now > (previous = Volatile.Read(ref last)) && Interlocked.CompareExchange(ref last, now, previous) != previous) { }
        Interlocked.Increment(ref Received);
    }

    // Audit missing sequence numbers independently of service counters. Lane 1 is playerId % 4 == 0.
    public (int critical, int otherLanes) Missing()
    {
        int critical = 0, other = 0;
        if (Received != Count)
        {
            for (int n = 0; n < us.Length; n++)
            {
                if (Volatile.Read(ref us[n]) != 0) continue;
                if (!Msg.IsDiscardableDownlink(Shape(n).Type)) critical++;
                if ((Target(n) & 3) != 0) other++;
            }
        }
        return (critical, other);
    }

    public static double P99(int[] values)
    {
        // 0.1 ms buckets. Missing observations count as missing, never as successes.
        int[] bins = new int[100_001];
        int total = 0;
        foreach (int v in values)
            if (v > 0) { bins[Math.Min(bins.Length - 1,(v + 99) / 100)]++; total++; }
        if (total == 0) return -1;
        long goal = (total * 99L + 99) / 100;
        for (int i=0; i<bins.Length; i++) if ((goal -= bins[i]) <= 0) return i / 10.0;
        return -1;
    }
    public double Latency => P99(us);
    public double PerSec => Math.Round(Received / Duration, 1);
    public static int Wait(long due)
    {
        long now;
        while ((now = Stopwatch.GetTimestamp()) < due)
        {
            if (due - now > Stopwatch.Frequency / 500) Thread.Sleep(1);
            else Thread.SpinWait(25);
        }
        return (int)((now - due) * 1_000_000L / Stopwatch.Frequency) + 1;
    }
}
