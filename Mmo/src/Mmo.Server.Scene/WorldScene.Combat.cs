using System;
using System.Collections.Generic;
using Mmo.Core.Actor;
using Mmo.Core.Diagnostics;
using Mmo.Core.Timing;
using Mmo.Game.Combat;
using Mmo.Game.Items;
using Mmo.Game.Players;
using Mmo.Game.World;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Scene;

/// <summary>
/// 战斗/怪物/掉落部分。
/// <para>
/// 和移动一样：**只在 looper 线程上跑**，无锁。
/// </para>
/// </summary>
public sealed partial class WorldScene
{
    private static readonly CombatConfig FallbackConfig = CombatConfig.Empty;

    /// <summary>
    /// 伤害/治疗数字的可见半径（米）。
    /// <para>
    /// 旧实现按 3×3 格（72×72 米方框）广播，1200 人时一个事件要发 ~80 条；
    /// 伤害数字是纯表现，按半径裁剪后约 20 条。血条不依赖它——HP 走 10Hz 状态包。
    /// </para>
    /// </summary>
    private const float CombatNoticeRadius = 20f;

    /// <summary>读条/打断的可见半径。动作比伤害数字稍微远一点更自然。</summary>
    private const float CastNoticeRadius = 30f;

    /// <summary>战斗配置（可从外部替换做热更）。</summary>
    private CombatConfig _config;
    public CombatConfig Config => _config ?? FallbackConfig;
    public void SetConfig(CombatConfig cfg) => _config = cfg ?? FallbackConfig;

    // ---------------- 怪物 ----------------
    private readonly Dictionary<long, MonsterEntity> _monsters = new();
    private readonly List<MonsterEntity> _monsterList = new();

    // ---------------- 掉落 ----------------
    private readonly Dictionary<long, DropEntity> _drops = new();

    // ---------------- 复用缓冲（避免每帧分配）----------------
    private readonly List<CombatEvent> _events = new();
    private readonly List<ICombatEntity> _aoeTargets = new();
    private readonly List<AuraChange> _auraExpired = new();
    private readonly List<long> _broadcastIds = new();

    /// <summary>由外部在调度器启动后调用；内部只是投递，真正的刷怪在 looper 线程上。</summary>
    public void Startup() => Post(new SceneMessage(SceneMsgKind.Startup, 0));

    public int MonsterCount => _monsters.Count;
    public int DropCount => _drops.Count;

    // ================================================================
    //  刷怪
    // ================================================================

    /// <summary>按配置里的 spawn 点铺怪。启动时调用一次。</summary>
    public void SpawnFromConfig()
    {
        var cfg = Config;
        if (cfg?.Spawns == null) return;

        // 压测用倍率：MMO_MONSTER_MULT=10 → 每个刷新点 10 倍怪（默认 1，生产行为不变）。
        int mult = 1;
        var envMult = Environment.GetEnvironmentVariable("MMO_MONSTER_MULT");
        if (!string.IsNullOrEmpty(envMult) && int.TryParse(envMult, out int mv) && mv > 0 && mv <= 50)
            mult = mv;

        const int MaxTotal = 20_000;
        int total = 0;

        for (int i = 0; i < cfg.Spawns.Length; i++)
        {
            var sp = cfg.Spawns[i];
            if (sp.MapId != _mapId) continue;

            var tpl = cfg.Monster(sp.TemplateId);
            _respawnSecs[i] = sp.RespawnSec;
            if (tpl == null)
            {
                Log.Warn($"[{Name}] spawn 引用了不存在的怪物模板 {sp.TemplateId}");
                continue;
            }

            int count = Math.Max(1, sp.MaxCount) * mult;
            for (int k = 0; k < count && total < MaxTotal; k++, total++)
                SpawnMonster(tpl, sp, i);
        }

        Log.Info($"[{Name}] 刷出 {_monsters.Count} 只怪（{cfg.Spawns.Length} 个刷新点配置，倍率 {mult}）");
    }

    private MonsterEntity SpawnMonster(MonsterTemplate tpl, MonsterSpawn sp, int spawnIndex)
    {
        float angle = _rng.NextFloat() * MathF.PI * 2f;
        float r = _rng.NextFloat() * sp.Radius;

        var node = new AoiNode
        {
            WorldId = _nextWorldId++,
            Kind = EntityKind.Monster,
            X = sp.X + MathF.Cos(angle) * r,
            Z = sp.Z + MathF.Sin(angle) * r,
        };

        var m = new MonsterEntity
        {
            WorldId = node.WorldId,
            TemplateId = tpl.Id,
            Node = node,
            SpawnPointIndex = spawnIndex,
            SpawnX = sp.X,
            SpawnZ = sp.Z,
            MoveTargetX = node.X,
            MoveTargetZ = node.Z,
        };
        m.Init(tpl, tpl.MaxHp);
        node.Entity = m;

        _monsters[m.WorldId] = m;
        _monsterList.Add(m);
        _grid.Insert(node);
        _nodeIndex[node.WorldId] = node;

        return m;
    }

    // ================================================================
    //  每帧战斗推进
    // ================================================================

    private void CombatTick(long nowMs, ref bool anyMoved)
    {
        UpdateAuras(nowMs);
        UpdateMonsters(nowMs, ref anyMoved);

        // 掉落物过期扫描：每 4 tick（200ms）一次即可，没必要 20Hz 全表扫
        if (Frame % MmoConst.MonsterStateEveryNTick == 0) UpdateDrops(nowMs);

        if (Frame % MmoConst.RegenEveryNTick == 0) UpdateRegen();

        // 怪物状态同步 2Hz；具体条目还会做"有变化才发"过滤
        if (Frame % MmoConst.MonsterStateEveryNTick == 0) BroadcastMonsterStates();
    }

    /// <summary>每秒一次的 MP 回复。没有它，持续战斗的玩家会永久空蓝。</summary>
    private void UpdateRegen()
    {
        int gain = MmoConst.MpRegenPerSec;
        if (gain <= 0) return;

        foreach (var p in _players.Values)
        {
            if (!p.IsAlive) continue;
            if (p.Mp < p.MaxMp) p.Mp = Math.Min(p.MaxMp, p.Mp + gain);
        }
    }

    // ---------------------------------------------------------------- Buff

    private void UpdateAuras(long nowMs)
    {
        foreach (var p in _players.Values)
        {
            if (p.Auras == null || p.Auras.Count == 0) continue;

            _auraExpired.Clear();
            p.Auras.Update(nowMs, _auraExpired, OnAuraTick);

            for (int i = 0; i < _auraExpired.Count; i++)
            {
                var ch = _auraExpired[i];

                // 同上：按 30m 裁剪（自己一定收到）
                SendToNear(p, Msg.ResAuraChange, new ResAuraChange
                {
                    WorldId = p.WorldId,
                    AuraId = ch.AuraId,
                    Removed = true,
                }, CastNoticeRadius);
            }

            if (p.Auras.Dirty) CombatSystem.RefreshState(p);
        }

        for (int i = 0; i < _monsterList.Count; i++)
        {
            var m = _monsterList[i];
            if (!m.IsAlive || m.Auras == null || m.Auras.Count == 0) continue;

            _auraExpired.Clear();
            m.Auras.Update(nowMs, _auraExpired, OnAuraTick);
            if (m.Auras.Dirty) CombatSystem.RefreshState(m);
        }
    }

    /// <summary>DoT / HoT 结算。</summary>
    private void OnAuraTick(AuraDef def, Aura aura)
    {
        var effect = Config?.Effect(def.TickEffectId);
        if (effect == null) return;

        var owner = FindEntity(aura.CasterWorldId);
        var victim = aura.Owner;   // Apply 时写入，O(1)，不再全场景反查
        if (victim == null) return;

        _events.Clear();
        if (effect.Type == EffectType.Damage)
        {
            CombatSystem.ApplyDamage(owner ?? victim, victim, null, effect, _rng, _events, skipRangeCheck: true);
        }
        else if (effect.Type == EffectType.Heal)
        {
            CombatSystem.ApplyHeal(owner ?? victim, victim, effect, _events);
        }

        BroadcastEvents(_events);
        CheckDeaths(_events);
    }

    // ---------------------------------------------------------------- 怪物 AI

    private void UpdateMonsters(long nowMs, ref bool anyMoved)
    {
        if (_monsterList.Count == 0) return;

        // 分帧：每帧只跑 1/4 的怪，峰值降 4 倍，反应慢 0~200ms（可接受）
        int batch = (int)(Frame % 4);

        for (int i = 0; i < _monsterList.Count; i++)
        {
            var m = _monsterList[i];

            // 死亡等待重生
            if (!m.IsAlive)
            {
                if (m.RespawnAtMs > 0 && m.RespawnAtMs <= nowMs) RespawnMonster(m);
                continue;
            }

            if ((m.WorldId & 3) != batch) continue;

            StepMonsterAi(m, nowMs, ref anyMoved);
        }
    }

    private void StepMonsterAi(MonsterEntity m, long nowMs, ref bool anyMoved)
    {
        var tpl = m.Template;
        if (tpl == null) return;

        switch (m.Ai)
        {
            case AiState.Idle:
            {
                // 找目标有冷却 + 按 worldId 错峰：同屏几百人时这一步是 O(怪 × 人)，
                // 每 400~800ms 一次就够（aggro 反应慢 0.5s 玩家几乎无感）。
                if (nowMs < m.NextSearchMs) break;

                m.NextSearchMs = nowMs + 400L + (m.WorldId & 7) * 55L;

                var target = FindNearestPlayer(m, tpl.AggroRange);
                if (target != null)
                {
                    m.TargetWorldId = target.WorldId;
                    m.Ai = AiState.Chase;
                    m.LastCombatMs = nowMs;
                }
                break;
            }

            case AiState.Chase:
            {
                var target = FindPlayerByWorldId(m.TargetWorldId);
                if (target == null || !target.IsAlive || TooFarFromSpawn(m, tpl))
                {
                    m.Ai = AiState.Return;
                    m.TargetWorldId = 0;
                    break;
                }

                float distSq = MonsterEntity.DistanceSq(m.X, m.Z, target.X, target.Z);
                if (distSq <= tpl.AttackRange * tpl.AttackRange)
                {
                    m.Ai = AiState.Attack;
                    break;
                }

                // 追：朝目标走一小步
                MoveMonsterToward(m, target.X, target.Z, tpl.Speed, nowMs, ref anyMoved);
                break;
            }

            case AiState.Attack:
            {
                var target = FindPlayerByWorldId(m.TargetWorldId);
                if (target == null || !target.IsAlive || TooFarFromSpawn(m, tpl))
                {
                    m.Ai = AiState.Return;
                    m.TargetWorldId = 0;
                    break;
                }

                float distSq = MonsterEntity.DistanceSq(m.X, m.Z, target.X, target.Z);
                if (distSq > tpl.AttackRange * tpl.AttackRange * 1.44f)   // 1.2^2，留迟滞
                {
                    m.Ai = AiState.Chase;
                    break;
                }

                if (nowMs >= m.NextAttackMs)
                {
                    m.NextAttackMs = nowMs + (long)(tpl.AttackInterval * 1000f);
                    MonsterAttackPlayer(m, target);
                }
                break;
            }

            case AiState.Return:
            {
                float distSq = MonsterEntity.DistanceSq(m.X, m.Z, m.SpawnX, m.SpawnZ);
                if (distSq <= 1f)
                {
                    m.Ai = AiState.Idle;
                    m.Hp = m.MaxHp;
                    m.MoveTargetX = m.X;
                    m.MoveTargetZ = m.Z;
                    break;
                }

                MoveMonsterToward(m, m.SpawnX, m.SpawnZ, tpl.Speed * 1.5f, nowMs, ref anyMoved);
                break;
            }
        }
    }

    private bool TooFarFromSpawn(MonsterEntity m, MonsterTemplate tpl)
    {
        return MonsterEntity.DistanceSq(m.X, m.Z, m.SpawnX, m.SpawnZ) > tpl.LeashRange * tpl.LeashRange;
    }

    private void MoveMonsterToward(MonsterEntity m, float tx, float tz, float speed, long nowMs, ref bool anyMoved)
    {
        float dx = tx - m.X;
        float dz = tz - m.Z;
        float distSq = dx * dx + dz * dz;
        if (distSq < 0.0001f) return;

        float step = speed * (_frameDeltaMs / 1000f);
        float inv = 1f / MathF.Sqrt(distSq);

        float nx, nz;
        if (distSq <= step * step) { nx = tx; nz = tz; }
        else { nx = m.X + dx * inv * step; nz = m.Z + dz * inv * step; }

        m.Dir = MathF.Atan2(dx, dz);
        m.MoveTargetX = nx;
        m.MoveTargetZ = nz;

        // S1：只有跨格才需要"移动前"的观察者集合，格内移动视野不变
        if (WillCrossCell(m.Node, nx, nz)) FillObservers(m.Node, _obsBefore);
        bool crossed = _grid.Move(m.Node, nx, nz);

        if (crossed) NotifyEntityCrossCell(m.Node, _obsBefore, BuildView(m.Node));

        anyMoved = true;
    }

    /// <summary>怪物/掉落物跨格时，只做"别人看它"的差分。</summary>
    private void NotifyEntityCrossCell(AoiNode node, HashSet<long> before, EntityView view)
    {
        FillObservers(node, _obsAfter);

        var leave = new ResEntityLeave { WorldId = node.WorldId };
        foreach (var pid in before)
            if (!_obsAfter.Contains(pid))
                SendEntityLeave(pid, node.WorldId, leave);

        foreach (var pid in _obsAfter)
            if (!before.Contains(pid))
                SendEntityEnter(pid, node.WorldId, view);
    }

    private void MonsterAttackPlayer(MonsterEntity m, PlayerEntity target)
    {
        var skill = Config?.Skill(m.Template.MeleeSkillId) ?? MakeFallbackMeleeSkill(m);

        _events.Clear();
        CombatSystem.ApplyDamage(m, target, skill, null, _rng, _events);

        // 挨打会打断读条（回退 25%）
        if (target.Combat == CombatState.Casting) PushbackCast(target, 0.25f);

        target.LastCombatMs = NowMs;

        BroadcastEvents(_events);
        CheckDeaths(_events);
    }

    private long NowMs => FrameClock.NowMs;

    private static SkillDef MakeFallbackMeleeSkill(MonsterEntity m) => new()
    {
        Id = 0,
        Name = "普攻",
        Range = m.Template?.AttackRange ?? 2.5f,
    };

    // ---------------------------------------------------------------- 掉落

    private void UpdateDrops(long nowMs)
    {
        if (_drops.Count == 0) return;

        _dropExpired.Clear();
        foreach (var d in _drops.Values)
            if (d.ExpireMs > 0 && d.ExpireMs <= nowMs) _dropExpired.Add(d);

        for (int i = 0; i < _dropExpired.Count; i++)
            RemoveDrop(_dropExpired[i]);
    }

    private readonly List<DropEntity> _dropExpired = new();

    /// <summary>
    /// 掉落物硬上限。掉落物是 AOI 一等公民：数量一多会放大**每一次** Query9 和进出视野消息，
    /// 高击杀率地图 25 秒能把数量堆到几千。到上限就淘汰最老的。
    /// </summary>
    private const int MaxDrops = 2_000;

    /// <summary>掉落物生成顺序，用于达到上限时淘汰最老的。</summary>
    private readonly Queue<DropEntity> _dropFifo = new();

    /// <summary>移除一个掉落物并通知观察者（过期与淘汰共用）。</summary>
    private void RemoveDrop(DropEntity d)
    {
        if (!_drops.Remove(d.WorldId)) return;   // 已被拾取/已移除

        FillObservers(d.Node, _obsBefore);
        _grid.Remove(d.Node);
        _nodeIndex.Remove(d.WorldId);

        var leave = new ResEntityLeave { WorldId = d.WorldId };
        foreach (var pid in _obsBefore)
            SendEntityLeave(pid, d.WorldId, leave);
    }

    /// <summary>超出上限时淘汰最老的掉落物（跳过已经被拾取的）。</summary>
    private void TrimDrops()
    {
        while (_drops.Count > MaxDrops && _dropFifo.Count > 0)
        {
            var old = _dropFifo.Dequeue();
            if (old != null) RemoveDrop(old);
        }
    }

    private void SpawnDrop(int tid, int num, float x, float z, long ownerPlayerId, long instanceId)
    {
        var node = new AoiNode
        {
            WorldId = _nextWorldId++,
            Kind = EntityKind.Drop,
            X = x,
            Z = z,
        };

        var d = new DropEntity
        {
            WorldId = node.WorldId,
            Node = node,
            Tid = tid,
            Num = num,
            InstanceId = instanceId,
            OwnerPlayerId = ownerPlayerId,
            // 25 秒后消失：战斗量级拉起来以后，60 秒会让地图上同时躺着几千个掉落物，
            // 每个掉落物都是 AOI 实体，进出视野都要发消息，纯属自找负载。
            ExpireMs = NowMs + 25_000,
        };
        node.Entity = d;

        _drops[d.WorldId] = d;
        _grid.Insert(node);
        _nodeIndex[node.WorldId] = node;

        // 通知能看到掉落点的玩家
        var view = BuildView(node);
        FillObservers(node, _obsAfter);
        foreach (var pid in _obsAfter)
            SendEntityEnter(pid, node.WorldId, view);

        _dropFifo.Enqueue(d);
        if (_drops.Count > MaxDrops) TrimDrops();
    }

    // ================================================================
    //  客户端请求
    // ================================================================

    private void HandleCastRequest(long playerId, int skillId, long targetWorldId)
    {
        if (!_players.TryGetValue(playerId, out var p)) return;

        var skill = Config?.Skill(skillId);
        if (skill == null)
        {
            SendCastFail(p, skillId, ErrorCode.NotFound);
            return;
        }

        long now = NowMs;

        // ① 状态
        CombatSystem.RefreshState(p);
        if (!CombatRules.CanCast(p.Combat))
        {
            SendCastFail(p, skillId, ErrorCode.InvalidState);
            return;
        }

        // ② 冷却
        if (p.Cooldowns.TryGetValue(skillId, out long cdEnd) && now < cdEnd)
        {
            SendCastFail(p, skillId, ErrorCode.OnCooldown);
            return;
        }

        // ③ GCD
        if (now < p.GcdEndMs && !skill.IsMelee)
        {
            SendCastFail(p, skillId, ErrorCode.OnCooldown);
            return;
        }

        // ④ 蓝
        if (p.Mp < skill.CostMp)
        {
            SendCastFail(p, skillId, ErrorCode.NotEnoughMp);
            return;
        }

        // ⑤ 目标
        var target = FindEntity(targetWorldId) as ICombatEntity;
        if (skill.Target != TargetType.Self && skill.Target != TargetType.Circle && skill.Target != TargetType.Cone)
        {
            if (target == null || !target.IsAlive)
            {
                SendCastFail(p, skillId, ErrorCode.NotFound);
                return;
            }

            if (CombatSystem.DistSq(p, target) > skill.Range * skill.Range)
            {
                // 这个计数是"消息乱序"的温度计：施法若先于移动被处理，就会用旧位置判定超距。
                Interlocked.Increment(ref _castRangeFail);
                SendCastFail(p, skillId, ErrorCode.OutOfRange);
                return;
            }
        }

        // ⑥ 扣蓝 + 冷却
        p.Mp -= skill.CostMp;
        if (skill.Cooldown > 0f)
            p.Cooldowns[skillId] = now + (long)(skill.Cooldown * 1000f);

        if (!skill.IsMelee && skill.Cooldown <= 0f)
            p.GcdEndMs = now + 1500;      // 公共冷却 1.5s

        p.TargetWorldId = target?.WorldId ?? 0;

        // ⑦ 读条 or 瞬发
        if (skill.CastTime > 0.001f)
        {
            int frames = Math.Max(1, (int)MathF.Ceiling(skill.CastTime * MmoConst.TickRate));

            p.Combat = CombatState.Casting;
            p.Cast = new CastContext
            {
                SkillId = skillId,
                TargetWorldId = target?.WorldId ?? 0,
                StartMs = now,
                EndMs = now + (long)(skill.CastTime * 1000f),
            };
            p.Cast.TimerHandle = _timers.Schedule(Frame, frames, p.PlayerId, p.Generation, TimerKind.CastEnd, skillId);

            // 读条表现进战斗批量包（100ms 合并，半径 30 米）；
            // 施法者本人不需要——下面那条 ResCast 已经立刻回了。
            BroadcastCombat(p.Node, new CombatEventWire
            {
                Kind = CombatEventKind.CastStart,
                AttackerWorldId = p.WorldId,
                TargetWorldId = p.TargetWorldId,
                SkillId = skillId,
                Param = (int)(skill.CastTime * 1000f),
            }, radius: CastNoticeRadius, includeAttacker: false);
        }
        else
        {
            ResolveSkill(p, skill, target);
        }

        _downlink.Send(p.PlayerId, Msg.ResCast, new ResCast
        {
            Code = ErrorCode.Ok,
            SkillId = skillId,
            TargetWorldId = p.TargetWorldId,
        });
    }

    private void HandleMeleeRequest(long playerId, long targetWorldId)
    {
        if (!_players.TryGetValue(playerId, out var p)) return;
        if (!CombatRules.CanMelee(p.Combat)) return;

        long now = NowMs;
        if (now < p.NextMeleeMs) return;

        var target = FindEntity(targetWorldId) as ICombatEntity;
        if (target == null || !target.IsAlive) return;

        // 普攻射程用近战距离 3
        if (CombatSystem.DistSq(p, target) > 9f) return;

        p.NextMeleeMs = now + 1200;
        p.TargetWorldId = target.WorldId;
        p.GcdEndMs = now + 1200;

        var skill = Config?.Skill(1) ?? new SkillDef { Id = 1, Name = "普通攻击", Range = 3f };
        ResolveSkill(p, skill, target);

        _downlink.Send(p.PlayerId, Msg.ResCast, new ResCast
        {
            Code = ErrorCode.Ok,
            SkillId = skill.Id,
            TargetWorldId = target.WorldId,
        });
    }

    private void HandlePickup(long playerId, long dropWorldId)
    {
        if (!_players.TryGetValue(playerId, out var p)) return;

        if (!_drops.TryGetValue(dropWorldId, out var d))
        {
            _downlink.Send(p.PlayerId, Msg.ResPickup, new ResPickup { Code = ErrorCode.NotFound });
            return;
        }

        // 距离（5 米内）
        if (MonsterEntity.DistanceSq(p.X, p.Z, d.X, d.Z) > 25f)
        {
            _downlink.Send(p.PlayerId, Msg.ResPickup, new ResPickup { Code = ErrorCode.OutOfRange });
            return;
        }

        // 归属保护
        if (d.OwnerPlayerId != 0 && d.OwnerPlayerId != p.PlayerId)
        {
            _downlink.Send(p.PlayerId, Msg.ResPickup, new ResPickup { Code = ErrorCode.NoPermission });
            return;
        }

        // 从场景移除
        FillObservers(d.Node, _obsBefore);
        _grid.Remove(d.Node);
        _nodeIndex.Remove(d.WorldId);
        _drops.Remove(d.WorldId);

        var leave = new ResEntityLeave { WorldId = d.WorldId };
        foreach (var pid in _obsBefore)
            SendEntityLeave(pid, d.WorldId, leave);

        // 生成物品实例并通知 Base
        if (d.InstanceId <= 0) d.InstanceId = ItemIdGen.Next();
        OnPlayerGainItem?.Invoke(p.PlayerId, d.Tid, d.Num, d.InstanceId);

        _downlink.Send(p.PlayerId, Msg.ResPickup, new ResPickup
        {
            Code = ErrorCode.Ok,
            Tid = d.Tid,
            Num = d.Num,
            InstanceId = d.InstanceId,
        });

        Log.Info($"[{Name}] pickup player={p.PlayerId} tid={d.Tid} num={d.Num} inst={d.InstanceId}");
    }

    // ================================================================
    //  技能结算
    // ================================================================

    private void CompleteCast(PlayerEntity p, int skillId, long handle)
    {
        // 句柄校验：读条被推迟（PushbackCast 会取消旧 timer 并重排）时，
        // 旧 timer 若因为取消标记被回收而复活，不能让它提前完成读条。
        if (p.Combat != CombatState.Casting || p.Cast == null
            || p.Cast.SkillId != skillId || p.Cast.TimerHandle != handle)
            return;

        var skill = Config?.Skill(skillId);
        if (skill == null) { InterruptCast(p, CastInterruptReason.Unknown); return; }

        var target = FindEntity(p.Cast.TargetWorldId) as ICombatEntity;
        p.Cast = null;
        p.Combat = CombatState.Idle;

        ResolveSkill(p, skill, target);
    }

    private void ResolveSkill(PlayerEntity caster, SkillDef skill, ICombatEntity mainTarget)
    {
        _events.Clear();

        var effects = skill.EffectIds;
        for (int i = 0; i < effects.Length; i++)
        {
            var effect = Config?.Effect(effects[i]);
            if (effect == null) continue;

            switch (effect.Type)
            {
                case EffectType.Damage:
                {
                    if (effect.Radius > 0f)
                    {
                        CollectAoETargets(caster, mainTarget, effect.Radius, effect.MaxTargets);
                        for (int k = 0; k < _aoeTargets.Count; k++)
                        {
                            var t = _aoeTargets[k];
                            if (t.Faction == caster.Faction) continue;
                            CombatSystem.ApplyDamage(caster, t, skill, effect, _rng, _events, skipRangeCheck: true);
                        }
                    }
                    else if (mainTarget != null)
                    {
                        CombatSystem.ApplyDamage(caster, mainTarget, skill, effect, _rng, _events);
                    }
                    break;
                }

                case EffectType.Heal:
                {
                    var t = mainTarget ?? caster;
                    CombatSystem.ApplyHeal(caster, t, effect, _events);
                    break;
                }

                case EffectType.ApplyAura:
                {
                    var targets = effect.Radius > 0f
                        ? CollectAoETargets(caster, mainTarget, effect.Radius, effect.MaxTargets)
                        : null;

                    if (targets != null)
                    {
                        for (int k = 0; k < targets.Count; k++)
                        {
                            var t = targets[k];
                            if (CanApplyAura(caster, t, effect.AuraId))
                                CombatSystem.ApplyAura(caster, t, effect, Config, NowMs, _events);
                        }
                    }
                    else
                    {
                        var t = mainTarget ?? caster;
                        if (CanApplyAura(caster, t, effect.AuraId))
                            CombatSystem.ApplyAura(caster, t, effect, Config, NowMs, _events);
                    }
                    break;
                }

                case EffectType.RemoveAura:
                    CombatSystem.RemoveAura(mainTarget ?? caster, effect.AuraId, _events);
                    break;

                case EffectType.Teleport:
                    if (caster is PlayerEntity tp && effect.Value != 0f)
                    {
                        float nx = tp.X + MathF.Sin(tp.Dir) * effect.Value;
                        float nz = tp.Z + MathF.Cos(tp.Dir) * effect.Value;
                        TeleportPlayer(tp, nx, nz);
                    }
                    break;

                // Summon / Knockback / TriggerSkill：暂未实现
            }
        }

        BroadcastEvents(_events);
        CheckDeaths(_events);
        CombatSystem.RefreshState(caster);
    }

    private readonly List<ICombatEntity> _aoeResult = new();

    /// <summary>Buff 只给同阵营，Debuff 只给敌对阵营（Self 施法时同阵营允许）。</summary>
    private bool CanApplyAura(ICombatEntity caster, ICombatEntity target, int auraId)
    {
        if (target == null) return false;
        var def = Config?.Aura(auraId);
        if (def == null) return false;

        return CombatRules.CanApplyAura(caster.Faction, target.Faction, def.IsDebuff);
    }

    /// <summary>瞬移（技能/传送）：立即改坐标，不走移动插值。</summary>
    private void TeleportPlayer(PlayerEntity p, float x, float z)
    {
        // 只有跨格才需要"移动前"的观察者集合（同 S1）
        bool willCross = WillCrossCell(p.Node, x, z);
        if (willCross) FillObservers(p.Node, _obsBefore);

        // 传送打断读条：否则读条会在新位置结算
        if (p.Cast != null)
        {
            _timers.Cancel(p.Cast.TimerHandle);
            p.Cast = null;
            if (p.Combat == CombatState.Casting) p.Combat = CombatState.Idle;
        }

        p.TargetX = x;
        p.TargetZ = z;
        p.Moving = false;
        bool crossed = _grid.Move(p.Node, x, z);

        _downlink.Send(p.PlayerId, Msg.ResSyncStatus, new ResSyncStatus
        {
            WorldId = p.WorldId,
            X = p.X,
            Z = p.Z,
            Dir = p.Dir,
            Status = (byte)CharacterStatus.Idle,
        });

        if (crossed)
        {
            // 跨格：OnCellChanged 会给新观察者发 Enter（带新坐标）、给旧观察者发 Leave
            OnCellChanged(p, _obsBefore);
        }
        else
        {
            // 格内传送：观察者不变，直接用增量集合批量写位置（不再 Query9）
            foreach (var observer in p.Observers)
                _downlink.StageMove(observer.PlayerId, p.WorldId, p.X, p.Z, p.Dir);
        }
    }

    private List<ICombatEntity> CollectAoETargets(ICombatEntity caster, ICombatEntity center, float radius, int maxTargets)
    {
        _aoeResult.Clear();
        var origin = center ?? caster;
        if (origin == null) return _aoeResult;

        // 半径 < 24（格子大小），3×3 查询足够
        _grid.Query9(NodeOf(origin), _nodeBuf);
        float r2 = radius * radius;

        for (int i = 0; i < _nodeBuf.Count && _aoeResult.Count < maxTargets; i++)
        {
            var n = _nodeBuf[i];
            if (n.Entity is not ICombatEntity e) continue;
            if (e.WorldId == origin.WorldId) continue;
            if (MonsterEntity.DistanceSq(e.X, e.Z, origin.X, origin.Z) > r2) continue;
            _aoeResult.Add(e);
        }

        return _aoeResult;
    }

    // ================================================================
    //  死亡 / 经验 / 掉落
    // ================================================================

    private void CheckDeaths(List<CombatEvent> events)
    {
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (e.Type != CombatEventType.Death) continue;

            if (_monsters.TryGetValue(e.TargetWorldId, out var m))
                OnMonsterDied(m, e.AttackerWorldId);
            else if (_players.TryGetValue(e.TargetWorldId, out var p))
                OnPlayerDied(p, e.AttackerWorldId);
        }
    }

    private void OnMonsterDied(MonsterEntity m, long killerWorldId)
    {
        var tpl = m.Template;
        m.Combat = CombatState.Dead;
        m.Ai = AiState.Dead;
        m.RespawnAtMs = NowMs + (tpl != null ? GetRespawnSec(m) * 1000L : 30_000);

        // 从 AOI 移除（尸体不占格子）
        FillObservers(m.Node, _obsBefore);
        _grid.Remove(m.Node);
        _nodeIndex.Remove(m.WorldId);

        var death = new ResDeath { WorldId = m.WorldId, KillerWorldId = killerWorldId };
        foreach (var pid in _obsBefore)
            SendEntityDeath(pid, m.WorldId, death);   // 尸体不再发状态

        // 经验 + 掉落给最后一击的玩家
        var killer = FindPlayerByWorldId(killerWorldId);
        if (killer != null && tpl != null)
        {
            GrantExp(killer, tpl.Exp);
            RollDrops(tpl, killer, m.X, m.Z);
        }

        Log.Info($"[{Name}] monster died world={m.WorldId} tpl={m.TemplateId} killer={killerWorldId}");
    }

    private readonly Dictionary<int, int> _respawnSecs = new();

    private int GetRespawnSec(MonsterEntity m)
    {
        if (_respawnSecs.TryGetValue(m.SpawnPointIndex, out int s)) return s;
        return 30;
    }

    public void SetRespawnTable(Dictionary<int, int> table)
    {
        _respawnSecs.Clear();
        if (table != null)
            foreach (var kv in table) _respawnSecs[kv.Key] = kv.Value;
    }

    private void RespawnMonster(MonsterEntity m)
    {
        m.RespawnAtMs = 0;
        m.ResetHp();

        // 回到出生点，而不是死在哪儿就在哪儿复活
        m.Node.X = m.SpawnX;
        m.Node.Z = m.SpawnZ;
        m.MoveTargetX = m.SpawnX;
        m.MoveTargetZ = m.SpawnZ;
        m.Moving = false;
        m.Dir = _rng.NextFloat() * MathF.PI * 2f;

        var node = m.Node;
        _grid.Insert(node);
        _nodeIndex[m.WorldId] = node;

        // 通知周围玩家
        var view = BuildView(node);
        FillObservers(node, _obsAfter);
        foreach (var pid in _obsAfter)
            SendEntityEnter(pid, node.WorldId, view);

        Log.Debug($"[{Name}] monster respawn world={m.WorldId} pos=({m.SpawnX:F1},{m.SpawnZ:F1})");
    }

    private void OnPlayerDied(PlayerEntity p, long killerWorldId)
    {
        // 注意：ApplyDamage 在抛出 Death 事件前已经把 Combat 置为 Dead，
        // 这里不能用 Combat == Dead 做幂等判断，否则正常死亡会被直接跳过。
        if (p.Hp > 0) return;

        p.Hp = 0;
        p.Mp = 0;
        p.Combat = CombatState.Dead;
        p.Moving = false;
        p.Auras?.Clear();

        var death = new ResDeath { WorldId = p.WorldId, KillerWorldId = killerWorldId };
        SendToAll(p, Msg.ResDeath, death);
        _downlink.Send(p.PlayerId, Msg.ResPlayerVitals, new ResPlayerVitals
        {
            Hp = 0, MaxHp = p.MaxHp, Mp = 0, MaxMp = p.MaxMp,
        });

        Log.Info($"[{Name}] player died player={p.PlayerId} killer={killerWorldId}");

        // 5 秒后回出生点复活；Generation 让旧的读条/复活定时器失效
        p.Generation++;
        _timers.Schedule(Frame, MmoConst.TickRate * 5, p.PlayerId, p.Generation,
                         TimerKind.Respawn, 0);
    }

    /// <summary>玩家复活：回出生点、满血满蓝，并同步给本人。</summary>
    private void RespawnPlayer(PlayerEntity p)
    {
        if (p.Combat != CombatState.Dead) return;

        FillObservers(p.Node, _obsBefore);

        p.Combat = CombatState.Idle;
        p.Hp = p.MaxHp;
        p.Mp = p.MaxMp;
        p.Moving = false;
        p.Cast = default;
        p.TargetX = p.SpawnX;
        p.TargetZ = p.SpawnZ;
        p.Dir = 0f;

        bool crossed = _grid.Move(p.Node, p.SpawnX, p.SpawnZ);

        _downlink.Send(p.PlayerId, Msg.ResPlayerVitals, new ResPlayerVitals
        {
            Hp = p.Hp, MaxHp = p.MaxHp, Mp = p.Mp, MaxMp = p.MaxMp,
        });
        _downlink.Send(p.PlayerId, Msg.ResSyncStatus, new ResSyncStatus
        {
            WorldId = p.WorldId,
            X = p.X,
            Z = p.Z,
            Dir = p.Dir,
            Status = (byte)CharacterStatus.Idle,
        });

        // 复活点可能离死亡点很远：给观察者补一帧最新位置
        FillObservers(p.Node, _obsAfter);
        foreach (var pid in _obsAfter)
            _downlink.StageMove(pid, p.WorldId, p.X, p.Z, p.Dir);

        if (crossed) OnCellChanged(p, _obsBefore);

        CombatSystem.RefreshState(p);
        Log.Info($"[{Name}] player respawn player={p.PlayerId} pos=({p.X:F1},{p.Z:F1})");
    }

    private void GrantExp(PlayerEntity p, int exp)
    {
        if (exp <= 0) return;

        p.Exp += exp;
        bool levelUp = false;

        while (p.Exp >= p.ExpNext)
        {
            p.Exp -= p.ExpNext;
            p.Level++;
            p.ExpNext = DamagePipeline.ExpToNext(p.Level);
            levelUp = true;
        }

        if (levelUp)
        {
            p.RecalcStats();
            p.Hp = p.MaxHp;
            p.Mp = p.MaxMp;
        }

        _downlink.Send(p.PlayerId, Msg.ResExpGain, new ResExpGain
        {
            Exp = exp,
            Level = p.Level,
            ExpNow = p.Exp,
            ExpNext = p.ExpNext,
            LevelUp = levelUp,
        });

        OnPlayerGainExp?.Invoke(p.PlayerId, exp, p.Level, levelUp ? 1 : 0);
    }

    private readonly List<(int tid, int num)> _dropRolls = new();

    private void RollDrops(MonsterTemplate tpl, PlayerEntity killer, float x, float z)
    {
        var table = Config?.Drop(tpl.DropTableId);
        if (table == null || table.Entries == null) return;

        _dropRolls.Clear();
        for (int i = 0; i < table.Entries.Length; i++)
        {
            var e = table.Entries[i];
            if (!_rng.Chance(e.Chance)) continue;
            int num = _rng.NextInt(e.MinNum, e.MaxNum + 1);
            if (num > 0) _dropRolls.Add((e.Tid, num));
        }

        // 保底
        if (_dropRolls.Count == 0 && table.Guaranteed && table.Entries.Length > 0)
        {
            var e = table.Entries[0];
            _dropRolls.Add((e.Tid, Math.Max(1, e.MinNum)));
        }

        for (int i = 0; i < _dropRolls.Count; i++)
        {
            var (tid, num) = _dropRolls[i];
            float off = 1.5f;
            float dx = (_rng.NextFloat() - 0.5f) * off;
            float dz = (_rng.NextFloat() - 0.5f) * off;
            SpawnDrop(tid, num, x + dx, z + dz, killer.PlayerId, 0);
        }
    }

    // ================================================================
    //  广播
    // ================================================================

    private void BroadcastEvents(List<CombatEvent> events)
    {
        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            switch (e.Type)
            {
                case CombatEventType.Damage:
                {
                    var node = NodeOfWorldId(e.TargetWorldId);
                    if (node == null) break;

                    var wire = new CombatEventWire
                    {
                        Kind = CombatEventKind.Damage,
                        AttackerWorldId = e.AttackerWorldId,
                        TargetWorldId = e.TargetWorldId,
                        Amount = e.Amount,
                        Crit = e.Crit,
                        Miss = e.Miss,
                        SkillId = e.SkillId,
                    };

                    if (FindEntityByWorldId(e.TargetWorldId) is ICombatEntity t)
                    {
                        wire.TargetHp = t.Hp;
                        wire.TargetMaxHp = t.MaxHp;
                    }

                    BroadcastCombat(node, wire, hpTarget: node.Entity as PlayerEntity);
                    break;
                }

                case CombatEventType.Heal:
                {
                    var node = NodeOfWorldId(e.TargetWorldId);
                    if (node == null) break;

                    var wire = new CombatEventWire
                    {
                        Kind = CombatEventKind.Heal,
                        AttackerWorldId = e.AttackerWorldId,
                        TargetWorldId = e.TargetWorldId,
                        Amount = e.Amount,
                    };

                    if (FindEntityByWorldId(e.TargetWorldId) is ICombatEntity t)
                    {
                        wire.TargetHp = t.Hp;
                        wire.TargetMaxHp = t.MaxHp;
                    }

                    BroadcastCombat(node, wire, hpTarget: node.Entity as PlayerEntity);
                    break;
                }

                case CombatEventType.AuraChanged:
                {
                    var node = NodeOfWorldId(e.TargetWorldId);
                    if (node == null) break;

                    var msg = new ResAuraChange
                    {
                        WorldId = e.TargetWorldId,
                        AuraId = e.AuraId,
                        Stacks = e.Stacks,
                        RemainMs = e.RemainMs,
                        Removed = e.Removed,
                        CasterWorldId = e.AttackerWorldId,
                    };

                    // Buff 图标只对近处有意义：按 30m 裁剪，别跟着 3×3 全量发
                    BroadcastAroundRadius(node, Msg.ResAuraChange, msg, CastNoticeRadius);
                    break;
                }

                // Death 由 CheckDeaths 单独处理（要联动经验/掉落）
            }
        }
    }

    /// <summary>
    /// 伤害/治疗事件的可见压力测试：只发给目标周围 <see cref="CombatNoticeRadius"/> 内的玩家，
    /// 并且合并进观察者的 <c>ResCombatBatch</c>，不再一条事件一个包。
    /// <para>
    /// 血条不依赖这个距离：被打的是玩家时，同时把 HP 写进 10Hz 的实体状态包，
    /// 20 米外的观察者依然能看到正确血量。
    /// </para>
    /// </summary>
    private void BroadcastCombat(AoiNode node, CombatEventWire wire, PlayerEntity hpTarget = null,
                                 float radius = CombatNoticeRadius, bool includeAttacker = true)
    {
        var attacker = includeAttacker ? FindPlayerByWorldId(wire.AttackerWorldId) : null;
        long attackerPid = attacker?.PlayerId ?? 0;

        _grid.Query9(node, _nodeBuf0);
        float r2 = radius * radius;
        float nx = node.X;
        float nz = node.Z;

        for (int i = 0; i < _nodeBuf0.Count; i++)
        {
            var n = _nodeBuf0[i];
            if (n.Kind != EntityKind.Player) continue;

            var p = (PlayerEntity)n.Entity;
            float d2 = MonsterEntity.DistanceSq(p.X, p.Z, nx, nz);

            // 攻击者永远要看到自己的伤害数字，哪怕刚好在半径边缘外
            if (p.PlayerId == attackerPid || d2 <= r2)
                _downlink.StageCombat(p.PlayerId, wire);

            // 血条只给 48m 内（和 LOD 中档一致）：50 米外的血条没人看，
            // 而每个伤害事件给 3×3 内所有人都 StageHp 是几十万次/秒的无谓字典写。
            if (hpTarget != null && d2 <= LodMidSq)
                _downlink.StageHp(p.PlayerId, hpTarget.WorldId, hpTarget.Hp);
        }
    }

    /// <summary>只发给半径内的玩家（读条/打断这类表现事件）。</summary>
    private void BroadcastAroundRadius(AoiNode node, uint msgId, IMessage msg, float radius, long skipPlayerId = 0)
    {
        _broadcastIds.Clear();
        _grid.Query9(node, _nodeBuf0);
        float r2 = radius * radius;
        float nx = node.X;
        float nz = node.Z;

        for (int i = 0; i < _nodeBuf0.Count; i++)
        {
            var n = _nodeBuf0[i];
            if (n.Kind != EntityKind.Player) continue;

            var p = (PlayerEntity)n.Entity;
            if (p.PlayerId == skipPlayerId) continue;
            if (MonsterEntity.DistanceSq(p.X, p.Z, nx, nz) > r2) continue;
            _broadcastIds.Add(p.PlayerId);
        }

        if (_broadcastIds.Count > 0) _downlink.Broadcast(_broadcastIds, msgId, msg);
    }

    /// <summary>发给"能看到这个节点"的所有玩家（含自己，可指定排除某个玩家）。</summary>
    private void BroadcastAround(AoiNode node, uint msgId, IMessage msg, long skipPlayerId = 0)
    {
        _broadcastIds.Clear();
        _grid.Query9(node, _nodeBuf0);
        for (int i = 0; i < _nodeBuf0.Count; i++)
        {
            var n = _nodeBuf0[i];
            if (n.Kind != EntityKind.Player) continue;

            long pid = ((PlayerEntity)n.Entity).PlayerId;
            if (pid == skipPlayerId) continue;
            _broadcastIds.Add(pid);
        }

        if (_broadcastIds.Count > 0) _downlink.Broadcast(_broadcastIds, msgId, msg);
    }

    /// <summary>发给玩家自己 + 周围能看见他的人（自己不会重复收到）。</summary>
    private void SendToAll(PlayerEntity p, uint msgId, IMessage msg)
    {
        _downlink.Send(p.PlayerId, msgId, msg);
        BroadcastAround(p.Node, msgId, msg, skipPlayerId: p.PlayerId);
    }

    /// <summary>发给玩家自己 + 半径内的人（读条/打断用，表现事件不需要发满整个视野）。</summary>
    private void SendToNear(PlayerEntity p, uint msgId, IMessage msg, float radius)
    {
        _downlink.Send(p.PlayerId, msgId, msg);
        BroadcastAroundRadius(p.Node, msgId, msg, radius, skipPlayerId: p.PlayerId);
    }

    private void BroadcastMonsterStates()
    {
        if (_monsterList.Count == 0) return;

        // 广播序号（每 4 tick 一次），LOD 分频要用它而不是 Frame（见 IsDue 注释）
        long seq = Frame >> 2;

        // 第一步：把"有变化"的怪按 AOI 格分组。
        // 同一格里的怪，3×3 覆盖的玩家集合完全相同，所以 Query9 每格只做一次。
        _monsterCellGroups.Clear();
        _monsterCellKeys.Clear();

        for (int i = 0; i < _monsterList.Count; i++)
        {
            var m = _monsterList[i];
            if (!m.IsAlive) continue;

            // 2Hz 之上再加一层：HP/AI/目标/位置都没变的怪直接跳过
            if (!MonsterStateChanged(m)) continue;

            long key = ((long)m.Node.CellX << 32) ^ (uint)m.Node.CellZ;
            if (!_monsterCellGroups.TryGetValue(key, out var list))
            {
                list = new List<MonsterEntity>(8);
                _monsterCellGroups[key] = list;
                _monsterCellKeys.Add(key);
            }

            list.Add(m);
        }

        // 第二步：每格查一次 3×3，再对该格的怪逐个筛观察者。
        // 原来每只怪都 Query9 一次，同屏 1800 人时是 O(怪×人) 的灾难。
        for (int c = 0; c < _monsterCellKeys.Count; c++)
        {
            var list = _monsterCellGroups[_monsterCellKeys[c]];
            _grid.Query9(list[0].Node, _nodeBuf0);

            for (int j = 0; j < list.Count; j++)
            {
                var m = list[j];
                var node = m.Node;

                _broadcastIds.Clear();
                for (int k = 0; k < _nodeBuf0.Count; k++)
                {
                    var n = _nodeBuf0[k];
                    if (n.Kind != EntityKind.Player) continue;

                    long pid = ((PlayerEntity)n.Entity).PlayerId;

                    // 怪物状态也按距离分档（近 5Hz / 中 2.5Hz / 远 1Hz），并在拥塞时按距离裁剪。
                    var tier = TierOf(n, node);
                    byte cong = _downlink.CongestionLevel(pid);
                    if (cong > 0 && tier == LodTier.Far) { _congCulled++; continue; }
                    if (cong > 1 && tier == LodTier.Mid) { _congCulled++; continue; }

                    if (!IsDue(tier, seq, (int)(pid & 7)))
                    {
                        if (tier == LodTier.Mid) _lodMidSkipped++;
                        else _lodFarSkipped++;
                        continue;
                    }

                    _broadcastIds.Add(pid);
                }

                if (_broadcastIds.Count == 0) continue;

                m.LastSentHp = m.Hp;
                m.LastSentAi = (byte)m.Ai;
                m.LastSentTarget = m.TargetWorldId;
                m.LastSentX = m.X;
                m.LastSentZ = m.Z;

                // 不直接发 ResMonsterState，写入各观察者的 outbox，由 100ms 聚合包统一发
                for (int k = 0; k < _broadcastIds.Count; k++)
                {
                    _downlink.StageMonster(_broadcastIds[k], m.WorldId, m.X, m.Z, m.Dir,
                                           m.Hp, (byte)m.Ai, m.TargetWorldId);
                }
            }
        }
    }

    private readonly Dictionary<long, List<MonsterEntity>> _monsterCellGroups = new();
    private readonly List<long> _monsterCellKeys = new();
    private static bool MonsterStateChanged(MonsterEntity m)
        => m.Hp != m.LastSentHp
        || (byte)m.Ai != m.LastSentAi
        || m.TargetWorldId != m.LastSentTarget
        || MathF.Abs(m.X - m.LastSentX) > 0.05f
        || MathF.Abs(m.Z - m.LastSentZ) > 0.05f;

    // ================================================================
    //  读条打断
    // ================================================================

    private void InterruptCast(PlayerEntity p, CastInterruptReason reason)
    {
        if (p.Cast == null) return;

        int skillId = p.Cast.SkillId;
        _timers.Cancel(p.Cast.TimerHandle);
        p.Cast = null;
        p.Combat = CombatState.Idle;

        var msg = new ResCastInterrupt
        {
            CasterWorldId = p.WorldId,
            SkillId = skillId,
            Reason = (byte)reason,
        };
        SendToNear(p, Msg.ResCastInterrupt, msg, CastNoticeRadius);
    }

    /// <summary>读条被击退：取消原定时器，按剩余时间 ×(1+pushback) 重排。</summary>
    private void PushbackCast(PlayerEntity p, float ratio)
    {
        if (p.Cast == null) return;

        long now = NowMs;
        long remain = p.Cast.EndMs - now;
        if (remain <= 0) return;

        _timers.Cancel(p.Cast.TimerHandle);

        long newEnd = now + (long)(remain * (1f + ratio));
        int frames = Math.Max(1, (int)((newEnd - now) / _frameDeltaMs));

        p.Cast.EndMs = newEnd;
        p.Cast.TimerHandle = _timers.Schedule(Frame, frames, p.PlayerId, p.Generation, TimerKind.CastEnd, p.Cast.SkillId);
    }

    private void SendCastFail(PlayerEntity p, int skillId, int code)
    {
        _downlink.Send(p.PlayerId, Msg.ResCast, new ResCast
        {
            Code = code,
            SkillId = skillId,
        });
    }

    // ================================================================
    //  实体查找
    // ================================================================

    private ICombatEntity FindEntity(long worldId)
    {
        if (worldId == 0) return null;
        return FindEntityByWorldId(worldId);
    }

    private ICombatEntity FindEntityByWorldId(long worldId)
    {
        if (_nodeIndex.TryGetValue(worldId, out var node))
            return node.Entity as ICombatEntity;
        return null;
    }

    private PlayerEntity FindPlayerByWorldId(long worldId)
    {
        if (worldId == 0) return null;
        if (_nodeIndex.TryGetValue(worldId, out var node) && node.Entity is PlayerEntity p)
            return p;
        return null;
    }

    private PlayerEntity FindNearestPlayer(MonsterEntity m, float range)
    {
        // 只需要"仇恨范围内有没有人"，不强求最近：
        // 找到第一个就返回，避免同屏几百人时把 3×3 内所有候选都算一遍距离。
        float r2 = range * range;

        _grid.Query9(m.Node, _nodeBuf0);
        for (int i = 0; i < _nodeBuf0.Count; i++)
        {
            var n = _nodeBuf0[i];
            if (n.Kind != EntityKind.Player) continue;

            var p = (PlayerEntity)n.Entity;
            if (!p.IsAlive) continue;

            if (MonsterEntity.DistanceSq(m.X, m.Z, p.X, p.Z) <= r2) return p;
        }

        return null;
    }

    private AoiNode NodeOf(ICombatEntity e)
    {
        if (e == null) return null;
        if (_nodeIndex.TryGetValue(e.WorldId, out var n)) return n;
        return null;
    }

    private AoiNode NodeOfWorldId(long worldId)
    {
        return _nodeIndex.TryGetValue(worldId, out var n) ? n : null;
    }
}
