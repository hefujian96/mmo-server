using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using Chan = System.Threading.Channels;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Gateway.Net;

public delegate void FrameHandler(TcpConnection conn, in FrameHeader header, ReadOnlySpan<byte> payload);

/// <summary>
/// 一条客户端连接。
/// <para>
/// **接收**：socket → <see cref="Pipe"/> → <see cref="SequenceReader{T}"/> 拆帧。
/// 不再手写"半包拷贝到缓冲区头部"那段逻辑——Pipe 自己管剩余数据。
/// </para>
/// <para>
/// **发送**：保留 <see cref="Chan.Channel{T}"/>（多线程安全入队），
/// 但攒批后用一次 <c>Socket.SendAsync(IList&lt;ArraySegment&gt;)</c> 做分散聚合写，
/// 把"一帧一次 syscall"降到"一批一次"。
/// </para>
/// <para>
/// 为什么发送方向没用 Pipe：<c>PipeWriter</c> 不支持多线程并发写，
/// 而 <see cref="Send(byte[])"/> 是从任意线程调用的（网关回包、场景推送、RPC 回调）。
/// </para>
/// </summary>
public sealed class TcpConnection
{
    private static long _nextId;

    private const int RecvChunkSize = 8 * 1024;

    /// <summary>普通帧（可丢）的待发送上限。</summary>
    private const int MaxPendingFrames = 512;

    /// <summary>关键帧（不可丢）的待发送字节上限；超了说明客户端根本不消费，直接断线。</summary>
    private const long MaxCriticalBytes = 1024 * 1024;

    /// <summary>一次 send 最多合并多少帧 / 多少字节。</summary>
    private const int MaxBatchFrames = 32;
    private const int MaxBatchBytes = 64 * 1024;

    public readonly long Id = Interlocked.Increment(ref _nextId);

    private readonly Socket _socket;
    private readonly Pipe _recvPipe;

    /// <summary>一帧待发送数据：Buffer 可能来自 ArrayPool（比 Length 大），发送完要归还。</summary>
    public readonly struct SendFrame
    {
        public readonly byte[] Buffer;
        public readonly int Length;
        public readonly bool Pooled;

        public readonly bool OrderedCritical;

        public SendFrame(byte[] buffer, int length, bool pooled, bool orderedCritical = false)
        {
            Buffer = buffer; Length = length; Pooled = pooled; OrderedCritical = orderedCritical;
        }
    }

    /// <summary>普通帧与有序场景帧使用同一 FIFO，分别限制普通帧数和关键帧字节。</summary>
    private readonly Chan.Channel<SendFrame> _sendQueue;

    /// <summary>关键帧（交易/邮件/背包/选角/进图结果）。永不丢弃，积压过多改为断线。</summary>
    private readonly Chan.Channel<SendFrame> _criticalQueue;

    /// <summary>两个队列共用一条唤醒信号，避免发送循环分别等两个 Channel。</summary>
    private readonly SemaphoreSlim _sendSignal = new(0);
    private readonly SocketSendWorkers _workers;
    private readonly List<ArraySegment<byte>> _batch = new(MaxBatchFrames);
    private readonly List<byte[]> _pooled = new(MaxBatchFrames);
    private int _started;

    private int _signaled;
    private void SignalSender()
    {
        if (_workers != null && Volatile.Read(ref _started) == 0) return;
        if (Interlocked.Exchange(ref _signaled, 1) != 0) return;
        if (_workers == null) _sendSignal.Release();
        else _workers.Post(this);
    }

    private int _pendingSends;
    private long _pendingCriticalBytes;
    private long _dropped;          // 因队列满被丢弃的帧数（背压判据）
    private int _closed;

    /// <summary>累计丢弃帧数。</summary>
    public long DroppedFrames => Interlocked.Read(ref _dropped);

    public readonly string RemoteAddress;
    public FrameHandler OnFrame;
    public Action<TcpConnection> OnClosed;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public TcpConnection(Socket socket) : this(socket, null) { }

    public TcpConnection(Socket socket, SocketSendWorkers workers)
    {
        _workers = workers;
        _socket = socket;
        _socket.NoDelay = true;

        _recvPipe = new Pipe(new PipeOptions(
            useSynchronizationContext: false,
            pauseWriterThreshold: 64 * 1024,     // 解析跟不上就暂停收包（背压）
            resumeWriterThreshold: 32 * 1024,
            minimumSegmentSize: RecvChunkSize));

        _sendQueue = Chan.Channel.CreateUnbounded<SendFrame>(new Chan.UnboundedChannelOptions
        {
            SingleReader = false, // Close 也可能并发回收剩余帧
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        _criticalQueue = Chan.Channel.CreateUnbounded<SendFrame>(new Chan.UnboundedChannelOptions
        {
            SingleReader = false, // Close 也可能并发回收剩余帧
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        try { RemoteAddress = socket.RemoteEndPoint?.ToString() ?? "?"; }
        catch { RemoteAddress = "?"; }
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _ = Task.Run(ReceiveLoopAsync);
        if (_workers == null) _ = Task.Run(SendLoopAsync);
        else WakeIfPending();
    }

    // ================================================================
    //  发送（任意线程调用，永不阻塞）
    // ================================================================

    internal enum Admission { Accepted, Invalid, Closed, FrameLimit, ByteLimit }

    /// <summary>入队一帧（可丢）。队列满时丢弃并计数，**不阻塞调用方**。</summary>
    public bool Send(byte[] frame, int length = -1, bool pooled = false)
        => EnqueueFrame(frame, length, pooled) == Admission.Accepted;

    internal Admission EnqueueFrame(byte[] frame, int length, bool pooled)
    {
        if (length < 0) length = frame?.Length ?? 0;
        if (frame == null || length == 0 || length > frame.Length) { ReturnIfPooled(frame, pooled); return Admission.Invalid; }
        if (IsClosed) { ReturnIfPooled(frame, pooled); return Admission.Closed; }

        if (Interlocked.Increment(ref _pendingSends) > MaxPendingFrames)
        {
            Interlocked.Decrement(ref _pendingSends);
            Interlocked.Increment(ref _dropped);
            Metrics.FrameDrop();
            ReturnIfPooled(frame, pooled);
            return Admission.FrameLimit;
        }

        if (!_sendQueue.Writer.TryWrite(new SendFrame(frame, length, pooled)))
        {
            Interlocked.Decrement(ref _pendingSends);
            Interlocked.Increment(ref _dropped);
            Metrics.FrameDrop();
            ReturnIfPooled(frame, pooled);
            return Admission.Closed;
        }

        SignalSender();
        return Admission.Accepted;
    }

    /// <summary>
    /// 入队一帧（不可丢）：交易结果、邮件、背包、选角/进图响应等。
    /// <para>
    /// 积压超过 <see cref="MaxCriticalBytes"/> 说明客户端根本不消费数据，
    /// 此时**断开连接**比无限占内存更安全（客户端重连后会重新拉取状态）。
    /// </para>
    /// </summary>
    public bool SendCritical(byte[] frame, int length = -1, bool pooled = false, bool ordered = false)
        => EnqueueCritical(frame, length, pooled, ordered) == Admission.Accepted;

    internal Admission EnqueueCritical(byte[] frame, int length, bool pooled, bool ordered)
    {
        if (length < 0) length = frame?.Length ?? 0;
        if (frame == null || length == 0 || length > frame.Length) { ReturnIfPooled(frame, pooled); return Admission.Invalid; }
        if (IsClosed) { ReturnIfPooled(frame, pooled); return Admission.Closed; }

        long pending = Interlocked.Add(ref _pendingCriticalBytes, length);

        if (pending > MaxCriticalBytes)
        {
            Interlocked.Add(ref _pendingCriticalBytes, -length);
            Log.Warn($"[conn {Id}] 关键消息积压 {pending} 字节，判定客户端不消费，断开");
            Close();
            ReturnIfPooled(frame, pooled);
            return Admission.ByteLimit;
        }

        // 场景事件与状态共用 FIFO，但必要事件占用独立字节配额，不能越过已经排队的状态。
        var writer = ordered ? _sendQueue.Writer : _criticalQueue.Writer;
        if (!writer.TryWrite(new SendFrame(frame, length, pooled, ordered)))
        {
            Interlocked.Add(ref _pendingCriticalBytes, -length);
            ReturnIfPooled(frame, pooled);
            return Admission.Closed;
        }

        SignalSender();
        return Admission.Accepted;
    }

    private static void ReturnIfPooled(byte[] frame, bool pooled)
    {
        if (pooled && frame != null) ArrayPool<byte>.Shared.Return(frame);
    }

    private void WakeIfPending()
    {
        if (!IsClosed && (_criticalQueue.Reader.TryPeek(out _) || _sendQueue.Reader.TryPeek(out _)))
            SignalSender();
    }

    internal void StartWrite() => _ = WriteReadyAsync();

    private async Task WriteReadyAsync()
    {
        try
        {
            // 一次最多各发一批，繁忙连接回到队尾。完成异步写之前不让同连接二次入队。
            await DrainQueueAsync(_criticalQueue.Reader, _batch, _pooled, critical: true).ConfigureAwait(false);
            await DrainQueueAsync(_sendQueue.Reader, _batch, _pooled, critical: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!IsClosed) Log.Debug($"[conn {Id}] send closed: {ex.Message}");
            Close();
        }
        finally
        {
            // 先释放独占标记再检查队列，涵盖最后一次 TryRead 与释放之间的并发写入。
            Interlocked.Exchange(ref _signaled, 0);
            WakeIfPending();
        }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            while (!IsClosed)
            {
                // 等到有数据（两个队列共用一条信号）
                await _sendSignal.WaitAsync().ConfigureAwait(false);
                Interlocked.Exchange(ref _signaled, 0);

                // 关键队列优先：先把交易/背包这类消息发完，再发状态同步
                await DrainQueueAsync(_criticalQueue.Reader, _batch, _pooled, critical: true).ConfigureAwait(false);
                await DrainQueueAsync(_sendQueue.Reader, _batch, _pooled, critical: false).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            Log.Debug($"[conn {Id}] send closed: {ex.Message}");
        }
        finally
        {
            Close();
        }
    }

    /// <summary>把一个队列里的帧攒批发完。</summary>
    private async Task DrainQueueAsync(Chan.ChannelReader<SendFrame> reader, List<ArraySegment<byte>> batch, List<byte[]> pooled, bool critical)
    {

        while (!IsClosed)
        {
            batch.Clear();
            pooled.Clear();
            int bytes = 0, criticalBytes = 0, ordinaryFrames = 0;

            while (batch.Count < MaxBatchFrames
                   && bytes < MaxBatchBytes
                   && reader.TryRead(out var frame))
            {
                batch.Add(new ArraySegment<byte>(frame.Buffer, 0, frame.Length));
                bytes += frame.Length;
                if (critical || frame.OrderedCritical) criticalBytes += frame.Length;
                else ordinaryFrames++;
                if (frame.Pooled) pooled.Add(frame.Buffer);
            }

            if (batch.Count == 0) return;
            int frames = batch.Count;

            try
            {
                // 不释放池化缓冲，直到最后一个分段也已完整写出。
                int remaining = bytes;
                while (remaining > 0)
                {
                    int sent = batch.Count == 1
                        ? await _socket.SendAsync(batch[0].AsMemory(), SocketFlags.None).ConfigureAwait(false)
                        : await _socket.SendAsync(batch, SocketFlags.None).ConfigureAwait(false);
                    if (sent <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                    remaining -= sent;
                    if (remaining > 0) Mmo.Shared.Protocol.SendSegments.Advance(batch, sent);
                }
            }
            finally
            {
                // 发完（或发失败）立即归还池化帧，避免 socket 错误时泄漏
                for (int i = 0; i < pooled.Count; i++) ArrayPool<byte>.Shared.Return(pooled[i]);
                if (criticalBytes > 0) Interlocked.Add(ref _pendingCriticalBytes, -criticalBytes);
                if (ordinaryFrames > 0) Interlocked.Add(ref _pendingSends, -ordinaryFrames);
            }

            for (int i = 0; i < frames; i++) Metrics.FrameOut();
            if (_workers != null)
            {
                batch.Clear();
                pooled.Clear();
                return;
            }
        }
    }

    // ================================================================
    //  接收
    // ================================================================

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!IsClosed)
            {
                Memory<byte> mem = _recvPipe.Writer.GetMemory(RecvChunkSize);

                int n = await _socket.ReceiveAsync(mem, SocketFlags.None).ConfigureAwait(false);
                if (n <= 0) break;

                _recvPipe.Writer.Advance(n);
                Metrics.FrameIn();

                // Flush 之后 reader 才看得到数据；若解析落后，这里会等待（背压）
                FlushResult flush = await _recvPipe.Writer.FlushAsync().ConfigureAwait(false);
                if (flush.IsCompleted) break;

                // 刚 flush 过，数据一定已就绪 —— 用同步 TryRead，省掉一次异步往返。
                if (!_recvPipe.Reader.TryRead(out ReadResult result)) continue;

                SequencePosition consumed = result.Buffer.Start;
                bool ok;

                try
                {
                    ok = ParseFrames(result.Buffer, ref consumed);
                }
                finally
                {
                    // 只推进已消费的部分，剩下的留在 Pipe 里等下次读
                    _recvPipe.Reader.AdvanceTo(consumed, result.Buffer.End);
                }

                if (!ok) break;
                if (result.IsCompleted) break;
            }
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            Log.Debug($"[conn {Id}] recv closed: {ex.Message}");
        }
        finally
        {
            try { _recvPipe.Writer.Complete(); } catch { }
            Close();
        }
    }

    /// <summary>按帧头切分。返回 false 表示帧非法要断开。</summary>
    private bool ParseFrames(ReadOnlySequence<byte> buffer, ref SequencePosition consumed)
    {
        var reader = new SequenceReader<byte>(buffer);

        while (true)
        {
            // 连帧头都不够：半包，保留在 Pipe 里
            if (reader.Remaining < FrameHeader.Size) break;

            if (!TryPeekHeader(ref reader, out FrameHeader header))
            {
                Metrics.DecodeErr();
                Log.Warn($"[conn {Id}] bad frame header, closing");
                return false;
            }

            int total = (int)header.Length;

            if (total < FrameHeader.Size || total > FrameHeader.MaxFrameLength)
            {
                Metrics.DecodeErr();
                Log.Warn($"[conn {Id}] illegal frame length {total}, closing");
                return false;
            }

            // 整帧还没到齐：半包，保留在 Pipe 里
            if (reader.Remaining < total) break;

            reader.Advance(FrameHeader.Size);

            int payloadLen = total - FrameHeader.Size;
            ReadOnlySpan<byte> payload = default;
            byte[] rented = null;

            if (payloadLen > 0)
            {
                if (!reader.TryReadExact(payloadLen, out ReadOnlySequence<byte> seq)) break;

                if (seq.IsSingleSegment)
                {
                    payload = seq.FirstSpan;
                }
                else
                {
                    // 跨段（少见）：拷到池化缓冲里
                    rented = ArrayPool<byte>.Shared.Rent(payloadLen);
                    seq.CopyTo(rented);
                    payload = rented.AsSpan(0, payloadLen);
                }
            }

            try
            {
                OnFrame?.Invoke(this, in header, payload);
            }
            catch (Exception ex)
            {
                Metrics.DecodeErr();
                Log.Error($"[conn {Id}] dispatch 0x{header.MsgId:X8} failed", ex);
            }
            finally
            {
                if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            }

            if (IsClosed) return false;
        }

        consumed = reader.Position;
        return true;
    }

    /// <summary>读帧头但不推进游标。跨段时拷到栈上。</summary>
    private static bool TryPeekHeader(ref SequenceReader<byte> reader, out FrameHeader header)
    {
        header = default;

        if (reader.UnreadSpan.Length >= FrameHeader.Size)
            return FrameHeader.TryRead(reader.UnreadSpan.Slice(0, FrameHeader.Size), out header);

        // 帧头跨段：拷 16 字节出来
        Span<byte> tmp = stackalloc byte[FrameHeader.Size];
        ReadOnlySequence<byte> head = reader.Sequence.Slice(reader.Position, FrameHeader.Size);
        head.CopyTo(tmp);

        return FrameHeader.TryRead(tmp, out header);
    }

    // ================================================================

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;

        // 先禁止写入，再回收尚未发送的池化帧并唤醒空闲发送协程。
        _sendQueue.Writer.TryComplete();
        _criticalQueue.Writer.TryComplete();
        if (_workers == null) SignalSender();
        while (_sendQueue.Reader.TryRead(out var frame))
        {
            if (frame.OrderedCritical) Interlocked.Add(ref _pendingCriticalBytes, -frame.Length);
            else Interlocked.Decrement(ref _pendingSends);
            ReturnIfPooled(frame.Buffer, frame.Pooled);
        }
        while (_criticalQueue.Reader.TryRead(out var control))
        {
            Interlocked.Add(ref _pendingCriticalBytes, -control.Length);
            ReturnIfPooled(control.Buffer, control.Pooled);
        }
        try { _recvPipe.Writer.Complete(); } catch { }
        try { _recvPipe.Reader.Complete(); } catch { }
        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        try { _socket.Close(); } catch { }

        Metrics.ConnClose();
        try { Interlocked.Exchange(ref OnClosed, null)?.Invoke(this); }
        catch (Exception ex) { Log.Warn($"[conn {Id}] close notification: {ex.Message}"); }
    }
}

/// <summary>TCP 监听器：只负责 accept，业务交给 OnAccepted。</summary>
public sealed class TcpServer
{
    private readonly Socket _listener;

    public Action<TcpConnection> OnAccepted;

    public TcpServer(int port)
    {
        _listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Bind(new IPEndPoint(IPAddress.Any, port));
        _listener.Listen(1024);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndPoint).Port;

    public async Task RunAsync(CancellationToken ct)
    {
        using var workers = SocketSendWorkers.FromEnvironment();
        Log.Info($"[gateway] listening on 0.0.0.0:{Port}");

        while (!ct.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Error("[gateway] accept failed", ex);
                continue;
            }

            var conn = new TcpConnection(socket, workers);
            Metrics.ConnOpen();

            // 顺序很重要：必须先挂 OnFrame 再启动读循环。
            // 否则读循环可能先读到客户端连上就发的第一个包（如 ReqAuth），
            // 此时 OnFrame 还是 null，这个包会被静默丢掉。
            OnAccepted?.Invoke(conn);
            conn.Start();
        }
    }

    public void Stop()
    {
        try { _listener.Close(); } catch { }
    }
}
