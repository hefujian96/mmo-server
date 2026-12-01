using System;
using System.Collections.Generic;

namespace Mmo.Game.Combat;

/// <summary>
/// 一个 Buff/Debuff 实例。
/// <para>
/// **不用定时器**：到期和周期结算都靠每帧扫描。
/// 理由：500 人 × 15 个 Buff = 7500 个，扫描一次是 7500 次比较（微秒级），
/// 比维护 7500 个堆节点 + 堆调整更便宜，也不会因为增删抖动堆。
/// </para>
/// </summary>
public sealed class Aura
{
    public int DefId;
    public long CasterWorldId;
    public int Stacks = 1;
    public long ExpireMs;
    public long NextTickMs;

    /// <summary>叠加模式为 Independent 时，同 DefId 允许多个实例。</summary>
    public int SlotIndex;
}

/// <summary>
/// 实体身上的 Buff 容器。所有方法都只在场景线程上调用，无锁。
/// </summary>
public sealed class AuraContainer
{
    private readonly List<Aura> _list = new();
    private readonly CombatConfig _cfg;

    public AuraContainer(CombatConfig cfg) => _cfg = cfg;

    public IReadOnlyList<Aura> All => _list;
    public int Count => _list.Count;

    public bool Has(int auraId)
    {
        for (int i = 0; i < _list.Count; i++)
            if (_list[i].DefId == auraId) return true;
        return false;
    }

    public Aura Find(int auraId)
    {
        for (int i = 0; i < _list.Count; i++)
            if (_list[i].DefId == auraId) return _list[i];
        return null;
    }

    public int StacksOf(int auraId)
    {
        var a = Find(auraId);
        return a?.Stacks ?? 0;
    }

    /// <summary>
    /// 施加 Buff。返回需要广播的变化。
    /// </summary>
    public AuraChange Apply(AuraDef def, long casterWorldId, long nowMs, float durationOverride = 0f)
    {
        if (def == null) return default;

        float dur = durationOverride > 0f ? durationOverride : def.Duration;
        long expire = nowMs + (long)(dur * 1000f);

        var existing = def.StackMode == AuraStackMode.Independent ? null : Find(def.Id);

        if (existing != null)
        {
            switch (def.StackMode)
            {
                case AuraStackMode.Refresh:
                    existing.ExpireMs = Math.Max(existing.ExpireMs, expire);
                    existing.CasterWorldId = casterWorldId;
                    return new AuraChange(def.Id, existing.Stacks, existing.ExpireMs - nowMs, false, casterWorldId);

                case AuraStackMode.Stack:
                    if (existing.Stacks < def.MaxStacks) existing.Stacks++;
                    existing.ExpireMs = Math.Max(existing.ExpireMs, expire);
                    existing.CasterWorldId = casterWorldId;
                    return new AuraChange(def.Id, existing.Stacks, existing.ExpireMs - nowMs, false, casterWorldId);
            }
        }

        var aura = new Aura
        {
            DefId = def.Id,
            CasterWorldId = casterWorldId,
            Stacks = 1,
            ExpireMs = expire,
            NextTickMs = def.TickEffectId > 0 && def.TickInterval > 0f
                ? nowMs + (long)(def.TickInterval * 1000f)
                : long.MaxValue,
        };
        _list.Add(aura);

        return new AuraChange(def.Id, 1, expire - nowMs, false, casterWorldId);
    }

    /// <summary>移除 Buff（驱散/主动取消）。</summary>
    public AuraChange Remove(int auraId)
    {
        for (int i = 0; i < _list.Count; i++)
        {
            if (_list[i].DefId != auraId) continue;
            _list.RemoveAt(i);
            return new AuraChange(auraId, 0, 0, true, 0);
        }
        return default;
    }

    /// <summary>
    /// 每帧推进：处理到期 + 周期效果。
    /// </summary>
    /// <param name="onTick">周期效果回调（DoT/HoT）。</param>
    public void Update(long nowMs, List<AuraChange> expired, Action<AuraDef, Aura> onTick)
    {
        for (int i = _list.Count - 1; i >= 0; i--)
        {
            var a = _list[i];
            var def = _cfg?.Aura(a.DefId);

            if (def != null && a.NextTickMs <= nowMs && def.TickInterval > 0f)
            {
                onTick?.Invoke(def, a);
                a.NextTickMs = nowMs + (long)(def.TickInterval * 1000f);
            }

            if (a.ExpireMs <= nowMs)
            {
                _list.RemoveAt(i);
                expired?.Add(new AuraChange(a.DefId, 0, 0, true, 0));
            }
        }
    }

    public void Clear() => _list.Clear();

    // ---------------- 属性聚合 ----------------

    public float AttackModifier()
    {
        float m = 0f;
        for (int i = 0; i < _list.Count; i++)
        {
            var d = _cfg?.Aura(_list[i].DefId);
            if (d != null) m += d.AttackPowerMod * _list[i].Stacks;
        }
        return m;
    }

    public float DamageTakenModifier()
    {
        float m = 0f;
        for (int i = 0; i < _list.Count; i++)
        {
            var d = _cfg?.Aura(_list[i].DefId);
            if (d != null) m += d.DamageTakenMod * _list[i].Stacks;
        }
        return m;
    }

    public float SpeedModifier()
    {
        float m = 0f;
        for (int i = 0; i < _list.Count; i++)
        {
            var d = _cfg?.Aura(_list[i].DefId);
            if (d != null) m += d.SpeedMod * _list[i].Stacks;
        }
        return m < -0.9f ? -0.9f : m;
    }

    public bool IsStunned
    {
        get
        {
            for (int i = 0; i < _list.Count; i++)
            {
                var d = _cfg?.Aura(_list[i].DefId);
                if (d != null && d.IsStun) return true;
            }
            return false;
        }
    }

    public bool IsSilenced
    {
        get
        {
            for (int i = 0; i < _list.Count; i++)
            {
                var d = _cfg?.Aura(_list[i].DefId);
                if (d != null && d.IsSilence) return true;
            }
            return false;
        }
    }
}

/// <summary>Buff 变化的快照，用于广播。</summary>
public readonly struct AuraChange
{
    public readonly int AuraId;
    public readonly int Stacks;
    public readonly long RemainMs;
    public readonly bool Removed;
    public readonly long CasterWorldId;

    public AuraChange(int auraId, int stacks, long remainMs, bool removed, long casterWorldId)
    {
        AuraId = auraId;
        Stacks = stacks;
        RemainMs = remainMs;
        Removed = removed;
        CasterWorldId = casterWorldId;
    }
}
