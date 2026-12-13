using System.Diagnostics;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Scene;

// 只有 flusher 写。wait=true 只由空闲发送线程使用，续体始终非阻塞取批。
public sealed partial class SceneDownlink
{
    internal sealed class SendQueue
    {
        internal sealed class Work : Mmo.Shared.Rpc.PushProgress
        {
            public long Enqueued, CompletedAt;
            public int Bytes;
            public GatewayPushItem[] Items;
            public List<GatewayPushItem> Tail;

            public GatewayPushBatch Materialize() => new() { Items = Items ?? Tail.ToArray() };
        }

        private readonly Queue<Work> _fifo = new(PushQueuePolicy.SenderQueueBatches);
        private Work _tail;
        private bool _closed;
        private long _bytes;
        private int _peak;
        internal long Admitted, Taken, Trimmed, Refused, Expired, AgeShed;
        internal readonly int MaxAgeMs;
        private bool _agePressure;

        internal SendQueue(int? ageMs = null)
        {
            if (ageMs.HasValue) MaxAgeMs = ageMs.Value;
            else if (int.TryParse(Environment.GetEnvironmentVariable("MMO_SCENE_PUSH_AGE_MS"), out int ms)
                     && ms is >= 50 and <= 3000) MaxAgeMs = ms;
        }

        internal bool AgePressure
        {
            get
            {
                if (MaxAgeMs <= 0) return false;
                lock (_fifo)
                {
                    // 有积压且等待已超预算时暂停新状态准入。等待回落到一半以下再放开。
                    if (_fifo.Count < 2) return _agePressure = false;
                    double wait = Stopwatch.GetElapsedTime(_fifo.Peek().Enqueued).TotalMilliseconds;
                    return _agePressure = wait >= (_agePressure ? MaxAgeMs / 2.0 : MaxAgeMs);
                }
            }
        }
        private string _firstLoss;

        // 单个 flusher 写，每个分片只留首个样例，不在发送路径同步写控制台。
        internal void NoteLoss(GatewayPushItem item)
        {
            _firstLoss ??= $"{DateTime.UtcNow:O}/{item.PlayerId}/0x{item.MsgId:X8}";
        }
        internal const int NormalLimit = PushQueuePolicy.SenderQueueBatches - 8;
        private const int ByteLimit = PushQueuePolicy.SenderQueueBatches * PushBatchBudget.MaxBatchBytes;
        internal bool UnderPressure
        {
            get { lock (_fifo) return _fifo.Count >= NormalLimit || _bytes >= NormalLimit * PushBatchBudget.MaxBatchBytes; }
        }

        // 普通批使用至多 120 个位置。预留区只追加必要事件，在同一 FIFO 尾部拼批，不越过前序消息。
        public bool Offer(List<GatewayPushItem> items, int bytes, bool reserved, out bool appended)
        {
            appended = false;
            lock (_fifo)
            {
                if (_closed || _bytes + bytes > ByteLimit) return false;
                if (reserved && _tail?.Tail != null && _tail.Bytes + bytes <= PushBatchBudget.MaxBatchBytes
                    && _tail.Tail.Count + items.Count <= MaxBatch)
                {
                    _tail.Tail.AddRange(items);
                    _tail.Bytes += bytes;
                    _bytes += bytes;
                    appended = true;
                    return true;
                }
                int limit = reserved ? PushQueuePolicy.SenderQueueBatches : NormalLimit;
                if (_fifo.Count >= limit) return false;
                var work = new Work { Enqueued = Stopwatch.GetTimestamp(), Bytes = bytes, Lane = (int)(items[0].PlayerId & 3) + 1 };
                if (reserved) work.Tail = new List<GatewayPushItem>(items);
                else work.Items = items.ToArray();
                _fifo.Enqueue(work);
                _tail = work;
                _bytes += bytes;
                Admitted++;
                _peak = Math.Max(_peak, _fifo.Count);
                if (_fifo.Count == 1) Monitor.Pulse(_fifo);
                return true;
            }
        }

        public Work Take(bool wait)
        {
            lock (_fifo)
            {
                while (_fifo.Count == 0)
                {
                    if (_closed || !wait) return null;
                    Monitor.Wait(_fifo);
                }
                var work = _fifo.Dequeue();
                _bytes -= work.Bytes;
                Taken++;
                if (_fifo.Count == 0) _tail = null;
                return work;
            }
        }

        public void Complete()
        {
            lock (_fifo)
            {
                _closed = true;
                Monitor.PulseAll(_fifo);
            }
        }

        public string Stats()
        {
            lock (_fifo)
            {
                long age = _fifo.TryPeek(out var w) ? (long)Stopwatch.GetElapsedTime(w.Enqueued).TotalMilliseconds : 0;
                return $"depth={_fifo.Count} peak={_peak} bytes={_bytes} ageMs={age} admitted={Admitted} taken={Taken} " +
                       $"trimmed={Interlocked.Read(ref Trimmed)} refused={Interlocked.Read(ref Refused)} firstLoss={_firstLoss ?? "-"} " +
                       $"maxAgeMs={MaxAgeMs} expired={Interlocked.Read(ref Expired)} ageShed={Interlocked.Read(ref AgeShed)}";
            }
        }
    }

    private void DropItem(GatewayPushItem it, bool recover)
    {
        Interlocked.Increment(ref _dropped);
        Interlocked.Increment(ref StatOf(it.MsgId).Dropped);
        if (recover && !Msg.IsDiscardableDownlink(it.MsgId))
        {
            Interlocked.Increment(ref _criticalDropped);
            RequestRecovery(it.PlayerId, it.SessionEpoch);
        }
        if (it.Owned) ReturnBody(it.Body);
        Interlocked.Decrement(ref _pending);
    }

    private long _expired, _ageShed;

    // 仅过滤已超过保鲜期的可丢帧，保留原有必要事件顺序。被移除项在此单独结算。
    internal void ExpireStates(SendQueue queue, GatewayPushBatch batch, long now)
    {
        if (queue.MaxAgeMs <= 0) return;
        var items = batch.Items;
        int kept = 0;
        foreach (var it in items)
        {
            if (it.EnqueuedMs > 0 && now - it.EnqueuedMs >= queue.MaxAgeMs && Msg.IsDiscardableDownlink(it.MsgId))
            {
                DropItem(it, false);
                continue;
            }
            items[kept++] = it;
        }
        if (kept == items.Length) return;
        Interlocked.Add(ref queue.Expired, items.Length - kept);
        Interlocked.Add(ref _expired, items.Length - kept);
        Array.Resize(ref items, kept);
        batch.Items = items;
    }

    internal void OfferBatch(SendQueue queue, ShardBucket shard)
    {
        bool agePressure = queue.AgePressure;
        bool pressure = agePressure || queue.UnderPressure;
        int before = shard.Items.Count;
        if (pressure)
        {
            int kept = 0;
            for (int i = 0; i < before; i++)
            {
                var it = shard.Items[i];
                if (!Msg.IsDiscardableDownlink(it.MsgId))
                {
                    shard.Items[kept++] = it;
                    continue;
                }
                shard.Bytes -= PushBatchBudget.ItemBytes(it.Body.Length);
                queue.NoteLoss(it);
                DropItem(it, false);
            }
            shard.Items.RemoveRange(kept, before - kept);
            if (agePressure)
            {
                Interlocked.Add(ref queue.AgeShed, before - kept);
                Interlocked.Add(ref _ageShed, before - kept);
            }
            Interlocked.Add(ref queue.Trimmed, before - kept);
            Interlocked.Add(ref _shed, before - kept);
            if (kept == 0) return;
        }
        // 发布队列前加一，避免极快 ACK 先于计数。合入队尾时撤销多计的一批。
        Interlocked.Increment(ref _senderQueueDepth);
        bool accepted = queue.Offer(shard.Items, shard.Bytes, pressure, out bool appended);
        if (!accepted || appended) Interlocked.Decrement(ref _senderQueueDepth);
        if (accepted) return;
        queue.NoteLoss(shard.Items[0]);
        Interlocked.Increment(ref _droppedBySenderQueue);
        Interlocked.Add(ref _refusedItems, shard.Items.Count);
        Interlocked.Add(ref queue.Refused, shard.Items.Count);
        foreach (var it in shard.Items) DropItem(it, true);
    }
}
