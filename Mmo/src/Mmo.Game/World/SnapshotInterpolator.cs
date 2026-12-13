using System;
using System.Collections.Generic;

namespace Mmo.Game.World;

/// <summary>一个实体的单个位置快照（客户端视角）。</summary>
public readonly struct SnapshotPoint
{
    public readonly long RecvMs;
    public readonly uint ServerTick;
    public readonly float X;
    public readonly float Z;
    public readonly float Dir;

    public SnapshotPoint(long recvMs, uint serverTick, float x, float z, float dir)
    {
        RecvMs = recvMs;
        ServerTick = serverTick;
        X = x;
        Z = z;
        Dir = dir;
    }
}

/// <summary>
/// 客户端插值器：把 10Hz 的绝对坐标快照，采样成任意时刻的连续位置。
/// <para>
/// 渲染时间 = now - InterpDelayMs；在两个快照之间线性插值；
/// 没有未来快照时按最近速度外推，最多 <see cref="MaxExtrapolationMs"/> 毫秒后冻结。
/// 不依赖网络/渲染，可在无头客户端或单测里直接验证。
/// </para>
/// </summary>
public sealed class SnapshotInterpolator
{
    /// <summary>默认渲染延迟：100ms 快照间隔的 1.5 倍。</summary>
    public const int DefaultInterpDelayMs = 150;

    /// <summary>没有新快照时最多外推多久；超过后冻结，避免越飘越远。</summary>
    public const int MaxExtrapolationMs = 200;

    private const int MaxSamples = 8;

    private readonly List<SnapshotPoint> _buf = new(MaxSamples);

    /// <summary>渲染时间相对"最新快照"的落后量。</summary>
    public int InterpDelayMs { get; set; } = DefaultInterpDelayMs;

    public int Count => _buf.Count;

    public long LastRecvMs => _buf.Count > 0 ? _buf[_buf.Count - 1].RecvMs : 0;

    /// <summary>累计触发外推的次数（诊断用）。</summary>
    public int Extrapolations { get; private set; }

    public void Clear() => _buf.Clear();

    /// <summary>收到一个快照。RecvMs 必须单调递增（TCP 顺序到达即可）。</summary>
    public void Push(long recvMs, uint serverTick, float x, float z, float dir)
    {
        if (_buf.Count > 0)
        {
            long last = _buf[_buf.Count - 1].RecvMs;
            if (recvMs <= last) recvMs = last + 1;
        }

        _buf.Add(new SnapshotPoint(recvMs, serverTick, x, z, dir));
        if (_buf.Count > MaxSamples) _buf.RemoveAt(0);
    }

    /// <summary>
    /// 采样当前应该显示的位置。返回 false 表示还没有任何快照。
    /// </summary>
    public bool TrySample(long nowMs, out float x, out float z, out float dir, out bool extrapolated)
    {
        x = z = dir = 0f;
        extrapolated = false;
        if (_buf.Count == 0) return false;

        long renderMs = nowMs - InterpDelayMs;

        // 找到第一个 RecvMs > renderMs 的快照
        int i = 0;
        while (i < _buf.Count && _buf[i].RecvMs <= renderMs) i++;

        // 渲染时间早于第一个快照：先显示第一帧
        if (i == 0)
        {
            var s = _buf[0];
            x = s.X; z = s.Z; dir = s.Dir;
            return true;
        }

        // 渲染时间晚于最后一个快照：按最近速度外推
        if (i >= _buf.Count)
        {
            var last = _buf[_buf.Count - 1];
            if (_buf.Count == 1)
            {
                x = last.X; z = last.Z; dir = last.Dir;
                return true;
            }

            var prev = _buf[_buf.Count - 2];
            float span = last.RecvMs - prev.RecvMs;
            if (span <= 0) span = 1;

            float dt = renderMs - last.RecvMs;
            if (dt <= 0)
            {
                x = last.X; z = last.Z; dir = last.Dir;
                return true;
            }

            float used = Math.Min(dt, MaxExtrapolationMs);
            x = last.X + (last.X - prev.X) / span * used;
            z = last.Z + (last.Z - prev.Z) / span * used;
            dir = last.Dir;
            extrapolated = true;
            Extrapolations++;
            return true;
        }

        // 正常情况：夹在两个快照之间线性插值
        var a = _buf[i - 1];
        var b = _buf[i];
        float t = (renderMs - a.RecvMs) / (float)(b.RecvMs - a.RecvMs);

        x = a.X + (b.X - a.X) * t;
        z = a.Z + (b.Z - a.Z) * t;
        dir = LerpAngle(a.Dir, b.Dir, t);
        return true;
    }

    private static float LerpAngle(float a, float b, float t)
    {
        float d = b - a;
        while (d > MathF.PI) d -= MathF.PI * 2f;
        while (d < -MathF.PI) d += MathF.PI * 2f;
        return a + d * t;
    }
}
