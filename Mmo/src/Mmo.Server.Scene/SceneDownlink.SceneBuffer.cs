using System;
using System.Collections.Generic;
using System.Threading;
using Mmo.Core.Collections;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Scene;

public sealed partial class SceneDownlink
{
    /// <summary>每张地图独占，在所属场景线程聚合。只共享编码后的发送队列和统计。</summary>
    public sealed class SceneBuffer
    {
        private readonly SceneDownlink _owner;
        private readonly Dictionary<long, PlayerOutbox> _outbox = new();
        private readonly Dictionary<long, List<CombatEventWire>> _combatBox = new();
        private readonly List<long> _pruneBuf = new(64);
        private int[] _stateSizeBuf;
        private long _lastPruneMs;
        private int _pruneParity;
        private int _reported;

        internal SceneBuffer(SceneDownlink owner) => _owner = owner;

        private void PublishCount(int count)
        {
            Interlocked.Add(ref _owner._statOutboxEntries, count - _reported);
            _reported = count;
        }

        /// <summary>
        /// 把"其他实体移动"暂存到观察者的 outbox（同 WorldId 覆盖，天然合并）。
        /// <para>场景线程独占，不编码、不入队；由 <see cref="FlushStates"/> 在聚合边界统一打包。</para>
        /// </summary>
        public void StageMove(long playerId, long worldId, float x, float z, float dir)
        {
            var st = MarkDirty(playerId, worldId);
            st.Xcm = (int)(x * 100f);
            st.Zcm = (int)(z * 100f);
            st.Dir = (int)(dir * 100f);
            // 用 OR 而不是赋值：同一周期里可能已经 Stage 过 HP，不能把标志位覆盖掉。
            st.Flags |= (byte)EntityStateFlags.Moved;
        }

        /// <summary>
        /// 把某个玩家的 HP 变化暂存给观察者。
        /// <para>
        /// 战斗伤害事件现在只发给 20 米内的玩家（见 <c>WorldScene.CombatNoticeRadius</c>），
        /// 血条必须走这条 10Hz 的状态包，否则 20 米外的观察者血条会一直停在旧值。
        /// </para>
        /// </summary>
        public void StageHp(long playerId, long worldId, int hp)
        {
            var st = MarkDirty(playerId, worldId);
            st.Hp = hp;
            st.Flags |= (byte)EntityStateFlags.Hp;
        }

        /// <summary>暂存怪物状态（位置/HP/AI/目标）。</summary>
        public void StageMonster(long playerId, long worldId, float x, float z, float dir,
                                 int hp, byte aiState, long targetWorldId)
        {
            var st = MarkDirty(playerId, worldId);
            st.Xcm = (int)(x * 100f);
            st.Zcm = (int)(z * 100f);
            st.Dir = (int)(dir * 100f);
            st.Hp = hp;
            st.AiState = aiState;
            st.TargetWorldId = targetWorldId;
            st.Flags = (byte)(EntityStateFlags.Moved | EntityStateFlags.Hp
                            | EntityStateFlags.Ai | EntityStateFlags.Target);
        }

        /// <summary>
        /// 聚合边界（每 100ms）：每个玩家一个 <see cref="ResEntityStates"/> 包。
        /// 只发有变化的玩家；发完把 dirty 标记清零、对象留用，稳态零分配。
        /// </summary>
        public void FlushStates(uint serverTick)
        {
            if (_outbox.Count == 0)
            {
                PublishCount(0);
                return;
            }

            long now = Environment.TickCount64;
            if (now - _lastPruneMs >= 5_000)
                PruneOutbox(now);

            foreach (var kv in _outbox)
            {
                var box = kv.Value;
                if (box.Dirty.Count == 0) continue;

                // 复用每个玩家的缓冲数组，不再每包 new EntityState[]
                int count = box.Dirty.Count;
                var states = box.EnsureBuffer(count);
                for (int i = 0; i < count; i++) states[i] = box.Dirty[i];

                // 手写编码（protobuf-net 在这个包上约 30µs，手写 3~5µs）。
                // 状态包是下行编码的大头：1800 人时占场景帧 28%。
                // 先量长度 → 从池里租恰好大小的缓冲 → 直接编码进去（避免每包 new byte[]）。
                ref int[] sizeBuf = ref _stateSizeBuf;
                int bodyLen = StatePacketWriter.Measure(states, count, serverTick, ref sizeBuf);
                var body = _owner.RentBody(BucketSize(bodyLen));

                if (StatePacketWriter.Write(states, count, serverTick, ref sizeBuf, body) != bodyLen)
                {
                    _owner.ReturnBody(body);
                    Interlocked.Increment(ref _owner._encodeFailed);
                    continue;
                }

                // 统计"真正入队"的包；被水位丢掉的不要算进 statePkts（否则监控会虚高）
                if (_owner.SendEncoded(kv.Key, Msg.ResEntityStates, body, owned: true, bodyLen: bodyLen))
                {
                    Interlocked.Increment(ref _owner._statePackets);
                    Interlocked.Add(ref _owner._stateEntities, count);
                    if (count > Interlocked.Read(ref _owner._stateEntsMax))
                        Interlocked.Exchange(ref _owner._stateEntsMax, count);
                }

                for (int i = 0; i < box.Dirty.Count; i++) box.Dirty[i].Flags = 0;
                box.Dirty.Clear();
            }

            // 快照给日志线程用（统计只读，不能在日志线程遍历 _outbox）
            PublishCount(OutboxEntries());
        }

        // ================================================================
        //  战斗事件批量通道（场景线程独占）
        //
        //  旧做法：一个伤害事件 → BroadcastAround → 3×3 格内每个玩家一条 ResDamage。
        //  1200 人 × 80 观察者 = 一个事件 80 条；群战 10 个事件/秒就是 800 条/秒。
        //
        //  新做法：事件先按观察者暂存，100ms 边界每个观察者合并成一条 ResCombatBatch。
        //  条数从 O(事件×观察者) 降到 O(有事件的观察者)。
        // ================================================================

        /// <summary>单个玩家一个窗口最多带几条战斗事件，防止极端群战把单包撑爆。</summary>
        private const int MaxCombatEventsPerFlush = 64;

        /// <summary>暂存一条战斗事件给某个观察者。场景线程独占，不编码、不入队。</summary>
        public void StageCombat(long playerId, CombatEventWire wire)
        {
            if (!_combatBox.TryGetValue(playerId, out var list))
                _combatBox[playerId] = list = new List<CombatEventWire>(8);

            if (list.Count >= MaxCombatEventsPerFlush)
            {
                Interlocked.Increment(ref _owner._combatDropped);   // 超了丢，下一窗口会补；但必须可见
                return;
            }

            list.Add(wire);
        }

        /// <summary>聚合边界：每个观察者一条 <see cref="ResCombatBatch"/>，发完清空复用。</summary>
        public void FlushCombat()
        {
            if (_combatBox.Count == 0) return;

            foreach (var kv in _combatBox)
            {
                var list = kv.Value;
                if (list.Count == 0) continue;

                _owner.Send(kv.Key, Msg.ResCombatBatch, new ResCombatBatch { Events = list.ToArray() });

                Interlocked.Add(ref _owner._combatEvents, list.Count);
                Interlocked.Increment(ref _owner._combatPkts);
                list.Clear();
            }
        }

        /// <summary>玩家离开场景：丢弃他的 outbox。</summary>
        internal void Clear()
        {
            _outbox.Clear();
            _combatBox.Clear();
            PublishCount(0);
        }

        public void ClearPlayer(long playerId)
        {
            _outbox.Remove(playerId);
            _combatBox.Remove(playerId);
        }

        /// <summary>
        /// 实体离开某玩家视野：丢弃该玩家 outbox 里的缓存对象，避免长跑字典随 worldId 增长。
        /// 若它刚好在本周期 dirty 里，也一并移除，避免发一条"已离开"的状态。
        /// </summary>
        public void ForgetState(long playerId, long worldId)
        {
            if (!_outbox.TryGetValue(playerId, out var box)) return;
            if (!box.States.TryGetValue(worldId, out var st)) return;

            box.States.Remove(worldId);
            if (st.Flags != 0) box.Dirty.Remove(st);
        }

        /// <summary>
        /// outbox 条目总数（遍历并发字典是安全的快照语义）。
        /// 日志线程读的是 <see cref="_statOutboxEntries"/>（<see cref="FlushStates"/> 每 100ms 刷新）。
        /// </summary>
        private int OutboxEntries()
        {
            int n = 0;
            foreach (var box in _outbox.Values) n += box.States.Count;
            return n;
        }

        /// <summary>单个玩家 outbox 超过上限时，优先淘汰不在 dirty 里的最旧条目。</summary>
        private void TrimOutbox(PlayerOutbox box)
        {
            var pruneBuf = _pruneBuf;
            pruneBuf.Clear();
            for (int s = 0; s < box.States.SlotCount; s++)
            {
                if (box.States.Count - pruneBuf.Count <= MaxOutboxStates) break;
                if (!box.States.TryGetSlot(s, out long key, out var st)) continue;
                if (st.Flags == 0) pruneBuf.Add(key);
            }

            for (int i = 0; i < pruneBuf.Count; i++)
                box.States.Remove(pruneBuf[i]);
        }

        /// <summary>
        /// 兜底清理：10 秒没被 Stage 过、且不在本周期 dirty 里的实体，从 outbox 删除。
        /// <para>正常路径由 ForgetState 在"离开视野"时即时删除；这里防的是漏网的 worldId。</para>
        /// </summary>
        private void PruneOutbox(long now)
        {
            long cutoff = now - 10_000;

            // 分片：每次只扫一半玩家（全量约 10 秒覆盖一次），避免 5 秒一次的全表遍历尖峰
            int parity = _pruneParity ^= 1;

            var pruneBuf = _pruneBuf;

            foreach (var kv in _outbox)
            {
                if ((int)(kv.Key & 1) != parity) continue;

                var box = kv.Value;
                if (box.States.Count == 0) continue;

                pruneBuf.Clear();
                for (int s = 0; s < box.States.SlotCount; s++)
                {
                    if (!box.States.TryGetSlot(s, out long key, out var st)) continue;
                    if (st.Flags == 0 && st.LastTouchedMs < cutoff) pruneBuf.Add(key);
                }

                for (int i = 0; i < pruneBuf.Count; i++)
                    box.States.Remove(pruneBuf[i]);
            }

            _lastPruneMs = now;
        }

        private EntityState MarkDirty(long playerId, long worldId)
        {
            if (!_outbox.TryGetValue(playerId, out var box))
                _outbox[playerId] = box = new PlayerOutbox();

            if (!box.States.TryGetValue(worldId, out var st))
            {
                // 注意：WorldId 必须为正（0 是哈希表的空槽标记），场景的 WorldId 从 1000001 起
                st = new EntityState { WorldId = worldId };
                box.States.Set(worldId, st);

                // 滞回：超上限 + slack 才裁一次（一次裁到上限），避免密集场景下 O(n²)
                if (box.States.Count > MaxOutboxStates + OutboxTrimSlack) TrimOutbox(box);
            }

            if (st.Flags == 0) box.Dirty.Add(st);   // 每周期只入 dirty 一次
            st.LastTouchedMs = Environment.TickCount64;
            return st;
        }

        private sealed class PlayerOutbox
        {
            /// <summary>
            /// WorldId → 状态对象（跨周期复用，避免每帧 new）。
            /// <para>
            /// 用扁平开放寻址表而不是 Dictionary：每个玩家一张 ~100~300 条的小表，
            /// 但 StageMove 每秒要查几十万次，Dictionary 的"桶数组+条目数组"两次随机跳转
            /// 在这个热路径上明显更贵。
            /// </para>
            /// </summary>
            public readonly LongObjectMap<EntityState> States = new(256);

            /// <summary>本周期有变化的实体（Flags != 0）。</summary>
            public readonly List<EntityState> Dirty = new();

            /// <summary>状态包编码用的复用数组（按需增长，不再每包 new）。</summary>
            public EntityState[] Buffer = Array.Empty<EntityState>();

            public EntityState[] EnsureBuffer(int count)
            {
                if (Buffer.Length < count)
                {
                    int cap = Math.Max(16, Buffer.Length);
                    while (cap < count) cap <<= 1;
                    Buffer = new EntityState[cap];
                }
                return Buffer;
            }

        }
    }
}
