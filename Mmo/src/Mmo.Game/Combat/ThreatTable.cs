using System;
using System.Collections.Generic;

namespace Mmo.Game.Combat;

/// <summary>
/// 仇恨表：每只怪一张。
/// <para>
/// 作用：决定怪打谁。规则（简化版 WoW）：
/// ① 治疗产生的仇恨 = 治疗量 × 0.5，记到治疗者头上
/// ② 嘲讽（Taunt）把目标仇恨顶到当前最高 + 10%
/// ③ 超出 leash 距离清空
/// </para>
/// </summary>
public sealed class ThreatTable
{
    private readonly Dictionary<long, float> _threat = new();
    private readonly List<KeyValuePair<long, float>> _buffer = new();

    public int Count => _threat.Count;

    public void Add(long worldId, float amount)
    {
        if (amount <= 0f) return;
        _threat.TryGetValue(worldId, out float cur);
        _threat[worldId] = cur + amount;
    }

    public float Get(long worldId) => _threat.TryGetValue(worldId, out float v) ? v : 0f;

    public void Remove(long worldId) => _threat.Remove(worldId);

    public void Clear() => _threat.Clear();

    /// <summary>嘲讽：把自己的仇恨顶到最高 +10%。</summary>
    public void Taunt(long worldId)
    {
        float top = TopThreat();
        _threat[worldId] = top * 1.1f + 1f;
    }

    public float TopThreat()
    {
        float top = 0f;
        foreach (var kv in _threat)
            if (kv.Value > top) top = kv.Value;
        return top;
    }

    /// <summary>
    /// 选目标：仇恨最高且仍然存活/在范围内。
    /// <paramref name="isValid"/> 由场景提供（查询实体是否还活着、是否超距）。
    /// </summary>
    public long SelectTarget(Func<long, bool> isValid)
    {
        long best = 0;
        float bestThreat = -1f;

        foreach (var kv in _threat)
        {
            if (kv.Value <= bestThreat) continue;
            if (isValid != null && !isValid(kv.Key)) continue;
            best = kv.Key;
            bestThreat = kv.Value;
        }

        return best;
    }

    /// <summary>清理已经不在场景/已死亡的目标。</summary>
    public void Prune(Func<long, bool> keep)
    {
        if (keep == null) return;

        _buffer.Clear();
        foreach (var kv in _threat)
            if (!keep(kv.Key)) _buffer.Add(kv);

        for (int i = 0; i < _buffer.Count; i++)
            _threat.Remove(_buffer[i].Key);

        _buffer.Clear();
    }
}
