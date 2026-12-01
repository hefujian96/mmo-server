using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Chan = System.Threading.Channels;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Protocol;

namespace Mmo.Server.Gateway.Net;

public delegate void FrameHandler(TcpConnection conn, in FrameHeader header, ReadOnlySpan<byte> payload);

/// <summary>
/// 一条客户端连接。
/// <para>
/// 读写分离：读在接收循环里同步分发；写走独立队列 + 写线程，
/// **任何业务线程（包括场景线程）调 <see cref="Send"/> 都不会阻塞**。
/// </para>
/// </summary>
public sealed class TcpConnection
{
    private static long _nextId;

    /// <summary>待发送队列超过这个数量就丢弃（低频包优先丢）。</summary>
    private const int MaxPendingFrames = 512;

    private const int RecvBufferSize = 16 * 1024;

    public readonly long Id = Interlocked.Increment(ref _nextId);

    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly Chan.Channel<byte[]> _sendQueue;
    private readonly byte[] _recvBuf = new byte[RecvBufferSize];
    private int _recvLen;
    private int _pendingSends;
    private int _closed;

    public readonly string RemoteAddress;
    public FrameHandler OnFrame;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public TcpConnection(Socket socket)
    {
        _socket = socket;
        _socket.NoDelay = true;
        _stream = new NetworkStream(socket, ownsSocket: false);
        _sendQueue = Chan.Channel.CreateUnbounded<byte[]>(new Chan.UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        try { RemoteAddress = socket.RemoteEndPoint?.ToString() ?? "?"; }
        catch { RemoteAddress = "?"; }
    }

    public void Start()
    {
        _ = Task.Run(ReceiveLoopAsync);
        _ = Task.Run(SendLoopAsync);
    }

    /// <summary>入队一帧。队列满时丢弃并计数（不阻塞调用方）。</summary>
    public void Send(byte[] frame)
    {
        if (IsClosed) return;

        if (Interlocked.Increment(ref _pendingSends) > MaxPendingFrames)
        {
            Interlocked.Decrement(ref _pendingSends);
            Metrics.FrameDrop();
            return;
        }

        if (!_sendQueue.Writer.TryWrite(frame))
        {
            Interlocked.Decrement(ref _pendingSends);
            Metrics.FrameDrop();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!IsClosed)
            {
                int n = await _stream.ReadAsync(_recvBuf.AsMemory(_recvLen)).ConfigureAwait(false);
                if (n <= 0) break;

                _recvLen += n;
                Metrics.FrameIn();
                if (!ProcessBuffer()) break;
            }
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            Log.Debug($"[conn {Id}] recv closed: {ex.Message}");
        }
        finally
        {
            Close();
        }
    }

    /// <summary>拆包。返回 false 表示要断开（非法长度）。</summary>
    private bool ProcessBuffer()
    {
        int offset = 0;

        while (_recvLen - offset >= FrameHeader.Size)
        {
            var span = _recvBuf.AsSpan(offset, _recvLen - offset);

            if (!FrameHeader.TryRead(span, out var header))
            {
                Metrics.DecodeErr();
                Log.Warn($"[conn {Id}] bad frame header, closing");
                return false;
            }

            int total = (int)header.Length;
            if (span.Length < total) break;   // 半包，等更多数据

            try
            {
                OnFrame?.Invoke(this, in header, span.Slice(FrameHeader.Size, total - FrameHeader.Size));
            }
            catch (Exception ex)
            {
                Metrics.DecodeErr();
                Log.Error($"[conn {Id}] dispatch 0x{header.MsgId:X8} failed", ex);
            }

            offset += total;
            if (IsClosed) return false;
        }

        if (offset > 0)
        {
            int remain = _recvLen - offset;
            if (remain > 0) Buffer.BlockCopy(_recvBuf, offset, _recvBuf, 0, remain);
            _recvLen = remain;
        }

        return true;
    }

    private async Task SendLoopAsync()
    {
        try
        {
            await foreach (var data in _sendQueue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                await _stream.WriteAsync(data).ConfigureAwait(false);
                Interlocked.Decrement(ref _pendingSends);
                Metrics.FrameOut();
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

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;

        try { _sendQueue.Writer.TryComplete(); } catch { }
        try { _stream.Dispose(); } catch { }
        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        try { _socket.Close(); } catch { }

        Metrics.ConnClose();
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
        _listener.Listen(512);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndPoint).Port;

    public async Task RunAsync(CancellationToken ct)
    {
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

            var conn = new TcpConnection(socket);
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
