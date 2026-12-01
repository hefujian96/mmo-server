using System;

namespace Mmo.Game.Combat;

/// <summary>
/// 随机数接口。**战斗必须走这里**，不许直接 new Random()。
/// 理由：压测要可复现（固定种子），数值验证要可重放。
/// </summary>
public interface IRandom
{
    /// <summary>[0,1)。</summary>
    float NextFloat();

    /// <summary>[min, max)。</summary>
    int NextInt(int min, int max);

    /// <summary>掷概率，value 为 0~1。</summary>
    bool Chance(float p);
}

/// <summary>
/// xorshift128+ 的简化版（够用、快、可复现）。
/// 不追求密码学强度——战斗随机不需要。
/// </summary>
public sealed class XorShiftRandom : IRandom
{
    private ulong _s0, _s1;

    public XorShiftRandom(ulong seed)
    {
        // splitmix64 初始化，避免全零种子
        _s0 = SplitMix(ref seed);
        _s1 = SplitMix(ref seed);
        if (_s0 == 0 && _s1 == 0) _s0 = 0x9E3779B97F4A7C15UL;
    }

    private static ulong SplitMix(ref ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        ulong z = x;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private ulong NextU64()
    {
        ulong s1 = _s0;
        ulong s0 = _s1;
        _s0 = s0;
        s1 ^= s1 << 23;
        _s1 = s1 ^ s0 ^ (s1 >> 18) ^ (s0 >> 5);
        return _s1 + s0;
    }

    public float NextFloat() => (NextU64() >> 40) * (1.0f / 16777216.0f);

    public int NextInt(int min, int max)
    {
        if (max <= min) return min;
        return min + (int)(NextU64() % (ulong)(max - min));
    }

    public bool Chance(float p)
    {
        if (p <= 0f) return false;
        if (p >= 1f) return true;
        return NextFloat() < p;
    }
}

/// <summary>线程不安全的快速随机（只在单线程场景用，例如 looper）。</summary>
public sealed class FastRandom : IRandom
{
    private uint _x;

    public FastRandom(uint seed) => _x = seed == 0 ? 2463534242u : seed;

    private uint Next()
    {
        // xorshift32
        _x ^= _x << 13;
        _x ^= _x >> 17;
        _x ^= _x << 5;
        return _x;
    }

    public float NextFloat() => (Next() >> 8) * (1.0f / 16777216.0f);

    public int NextInt(int min, int max)
    {
        if (max <= min) return min;
        return min + (int)(Next() % (uint)(max - min));
    }

    public bool Chance(float p)
    {
        if (p <= 0f) return false;
        if (p >= 1f) return true;
        return NextFloat() < p;
    }
}

/// <summary>固定随机：返回固定序列，用于单测。</summary>
public sealed class FixedRandom : IRandom
{
    private readonly float[] _values;
    private int _i;

    public FixedRandom(params float[] values) => _values = values;

    public float NextFloat()
    {
        if (_values.Length == 0) return 0.5f;
        var v = _values[_i % _values.Length];
        _i++;
        return v;
    }

    public int NextInt(int min, int max) => max <= min ? min : min + (int)(NextFloat() * (max - min));

    public bool Chance(float p) => NextFloat() < p;
}
