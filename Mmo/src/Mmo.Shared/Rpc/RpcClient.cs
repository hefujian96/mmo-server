using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Mmo.Shared.Protocol;
using Mmo.Shared.Messages;
using Mmo.Shared.Redis;

namespace Mmo.Shared.Rpc;

/// <summary>
/// RPC 客户端耗时分段诊断（手工排查用，常驻成本只有几个 Interlocked）。
/// <para>connect=建连 build=序列化 send=写 socket wait=等响应</para>
/// </summary>
public static class RpcDiag
{
    public static long ConnectTicks, BuildTicks, SendTicks, WaitTicks, Calls, PayloadBytes;
    public static long MaxWaitTicks;

    /// <summary>请求体超过单帧上限、被拒绝发送的次数（必须可见，不能静默丢）。</summary>
    public static long PayloadOverflows;

    /// <summary>单向发送次数（不等响应）。</summary>
    public static long OneWaySent;

    private static double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

    public static string Snapshot()
    {
        long n = Interlocked.Read(ref Calls);
        if (n <= 0) return "rpcDiag=n/a";
        return $"rpcDiag[calls={n} connectMs={Ms(Interlocked.Read(ref ConnectTicks)) / n:F1} " +
               $"buildMs={Ms(Interlocked.Read(ref BuildTicks)) / n:F1} " +
               $"sendMs={Ms(Interlocked.Read(ref SendTicks)) / n:F1} " +
               $"waitMs={Ms(Interlocked.Read(ref WaitTicks)) / n:F1} " +
               $"waitMaxMs={Ms(Interlocked.Read(ref MaxWaitTicks)):F1} " +
               $"avgKB={Interlocked.Read(ref PayloadBytes) / n / 1024} " +
               $"overflow={Interlocked.Read(ref PayloadOverflows)}]";
    }
}

/// <summary>
/// RPC 客户端：一条到目标服务的长连接 + 请求响应关联。
/// <para>
/// 语义（对应设计 §2.1）：
/// ① 超时 3 秒
/// ② 只对**幂等**操作重试，最多 1 次
/// ③ 资产写入使用 CommandId 回放，传输失败后由业务方决定是否重试
/// ④ 断连时在途请求立即失败
/// ⑤ 单连接在途上限 4096（背压）
/// </para>
/// </summary>
public sealed class RpcClient : IDisposable
{
    public const int DefaultTimeoutMs = 3000;
    public const int MaxInFlight = 4096;

    /// <summary>写 socket 的超时。TCP 发送缓冲被对端堵住时必须能放弃，否则发送线程会永远卡住。</summary>
    public const int SendTimeoutMs = 5000;

    /// <summary>
    /// 单请求 payload 硬上限。
    /// <para>
    /// 线上帧上限是 64KB（含 16B 帧头），RpcEnvelope 自身还有字段开销，
    /// 因此取 60KB。超过时直接返回 413 —— **绝不再静默发空 payload**。
    /// </para>
    /// </summary>
    public const int MaxPayloadBytes = 60 * 1024;

    private static readonly ConcurrentDictionary<string, RpcClient> _pool = new();

    private readonly string _service;
    private readonly MessageRegistry _registry = MessageRegistry.CreateDefault();
    private readonly ProtobufNetCodec _codec;

    // 每次重连独享一份等待表和发送锁，迟到的接收循环只清理自己的连接。
    private sealed class Connection
    {
        public readonly Socket Socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        public readonly SemaphoreSlim SendLock = new(1, 1);
        public readonly ConcurrentDictionary<long, TaskCompletionSource<RpcEnvelope>> Pending = new();
    }

    private readonly object _connectGate = new();
    private Task<Connection> _connecting;
    private Connection _connection;
    private bool _disposed;
    private long _reqId;
    private int _inFlight;
    public int InFlight => Volatile.Read(ref _inFlight);

    private readonly string _hostOverride;
    private readonly int _portOverride;

    /// <summary>只给推送通道记账，避免 base/scene 等其它 RPC 把诊断数据搅浑。</summary>
    private readonly bool _diagEnabled;

    private RpcClient(string service, string host = null, int port = 0)
    {
        _service = service;
        _hostOverride = host;
        _portOverride = port;
        _diagEnabled = service == "gatewayrpc";
        _codec = new ProtobufNetCodec(_registry);
        _registry.Add(Msg.RpcEnvelopeId, typeof(RpcEnvelope));
    }

    /// <summary>按服务名拿客户端（进程内共享连接）。</summary>
    public static RpcClient For(string service)
        => _pool.GetOrAdd(service, s => new RpcClient(s));

    /// <summary>
    /// 按**具体地址**拿客户端。
    /// <para>
    /// 用于服务有多个实例、且必须发给指定那一台的场景 ——
    /// 例如场景要把推送发回"玩家所在的那台网关"，而不是负载最低的那台。
    /// </para>
    /// <para>信封里的 Service 字段仍用基础服务名，服务端据此选处理器。</para>
    /// </summary>
    public static RpcClient ForEndpoint(string service, string host, int port)
        => _pool.GetOrAdd($"{service}@{host}:{port}", _ => new RpcClient(service, host, port));

    /// <summary>场景下行专用。每个明确的网关地址最多四条分片连接，信封仍使用 gatewayrpc。</summary>
    public static RpcClient ForPushShard(string host, int port, int shard)
    {
        if (string.IsNullOrEmpty(host)) throw new ArgumentException("Missing gateway host", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (shard is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(shard));
        return _pool.GetOrAdd($"gatewayrpc@{host}:{port}#push{shard}", _ => new RpcClient("gatewayrpc", host, port));
    }

    // ================================================================
    //  调用
    // ================================================================

    public Task<RpcEnvelope> CallAsync(RpcMethod method, IMessage req, int timeoutMs = DefaultTimeoutMs,
        bool idempotent = false, string opId = null, string traceId = null, long sceneKey = 0,
        long sessionEpoch = 0, string commandId = null, int positionLane = 0)
        => InvokeAsync(method, req, timeoutMs, idempotent, opId, traceId, sceneKey, sessionEpoch, commandId, false, positionLane);

    // 下行不重放。时间戳保留在发起进程，网关仅回传本地耗时。
    public Task<RpcEnvelope> PushAsync(GatewayPushBatch request, int timeoutMs, PushProgress progress)
        => InvokeAsync(RpcMethod.GatewayPush, request, timeoutMs, false, "", "", 0, 0, null, false, push: progress);

    public async Task<bool> PostAsync(RpcMethod method, IMessage req, int timeoutMs = DefaultTimeoutMs,
        string opId = null, string traceId = null, long sceneKey = 0, long sessionEpoch = 0, string commandId = null)
        => (await InvokeAsync(method, req, timeoutMs, false, opId, traceId, sceneKey, sessionEpoch,
            commandId, true).ConfigureAwait(false)).Code == 0;

    private async Task<RpcEnvelope> InvokeAsync(RpcMethod method, IMessage req, int timeoutMs, bool idempotent,
        string opId, string traceId, long sceneKey, long sessionEpoch, string commandId, bool oneWay, int positionLane = 0, PushProgress push = null)
    {
        var perf = PerfStats.For("client", _service, method);
        bool asset = AssetMethods.IsMutation(method);
        bool tracksWrite = asset || method == RpcMethod.DataAssetCommand;
        if (asset) commandId ??= Guid.NewGuid().ToString("N");
        RpcEnvelope Failure(int code, string message, bool sent) => new()
        {
            Code = code, Error = message, CommandId = commandId ?? "",
            Outcome = !tracksWrite ? AssetOutcome.Unspecified : sent ? AssetOutcome.Unknown : AssetOutcome.Rejected
        };
        if (timeoutMs <= 0) { perf?.Finish(504); return Failure(504, "RPC deadline exceeded", false); }
        if (Interlocked.Increment(ref _inFlight) > MaxInFlight)
        {
            Interlocked.Decrement(ref _inFlight);
            perf?.Finish(503);
            return Failure(503, "in-flight limit", false);
        }
        try
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            using var budget = new CancellationTokenSource(timeoutMs);
            if (push != null) push.Started = System.Diagnostics.Stopwatch.GetTimestamp();
            var payload = Serialize(req, out _);
            if (payload == null)
            {
                Interlocked.Increment(ref RpcDiag.PayloadOverflows);
                perf?.Finish(413);
                return Failure(413, "payload too large", false);
            }
            var env = new RpcEnvelope
            {
                Method = (int)method, Service = _service, Payload = payload, OneWay = oneWay,
                PositionLane = positionLane, PushLane = push?.Lane ?? 0,
                SceneKey = sceneKey, SessionEpoch = sessionEpoch, OpId = opId ?? "",
                TraceId = traceId ?? "", Idempotent = idempotent,
                CommandId = commandId ?? ""
            };
            var result = await CallOnceAsync(env, deadline, budget.Token, perf, push).ConfigureAwait(false);
            if (result.Code == 502 && idempotent && !string.IsNullOrEmpty(opId) &&
                !AssetMethods.IsMutation(method) && Environment.TickCount64 < deadline)
                result = await CallOnceAsync(env, deadline, budget.Token, perf).ConfigureAwait(false);
            if (asset && result.CommandId.Length == 0) result.CommandId = commandId;
            if (asset && result.Outcome == AssetOutcome.Unspecified && result.Code >= 500)
                result.Outcome = AssetOutcome.Unknown;
            perf?.Finish(result.Code);
            return result;
        }
        catch (OperationCanceledException) { perf?.Finish(504); return Failure(504, "RPC deadline exceeded", true); }
        catch (Exception ex) { perf?.Finish(502); return Failure(502, ex.Message, true); }
        finally { Interlocked.Decrement(ref _inFlight); }
    }

    private async Task<RpcEnvelope> CallOnceAsync(RpcEnvelope env, long deadline, CancellationToken ct, PerfStats.Series perf, PushProgress push = null)
    {
        long tA = System.Diagnostics.Stopwatch.GetTimestamp();
        Connection conn;
        using (perf?.Measure(PerfStats.Stage.Connect))
            conn = await ConnectAsync(ct).ConfigureAwait(false);
        long tB = System.Diagnostics.Stopwatch.GetTimestamp();
        env.RequestId = env.OneWay ? 0 : Interlocked.Increment(ref _reqId);
        var waiter = env.OneWay ? null : new TaskCompletionSource<RpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (waiter != null) conn.Pending[env.RequestId] = waiter;
        try
        {
            long tC = System.Diagnostics.Stopwatch.GetTimestamp();
            using (perf?.Measure(PerfStats.Stage.Send))
                await SendAsync(conn, env, deadline, ct, push).ConfigureAwait(false);
            if (waiter == null) return new RpcEnvelope();
            long tD = System.Diagnostics.Stopwatch.GetTimestamp();
            if (push != null)
            {
                push.Encoded = tA;
                push.BeforeLock = tC;
                push.Written = tD;
                push.FinishWrite();
            }
            RpcEnvelope result;
            using (perf?.Measure(PerfStats.Stage.Wait))
                result = await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
            long tE = System.Diagnostics.Stopwatch.GetTimestamp();
            if (push != null)
            {
                push.Read = result.PushReadAt;
                push.Decoded = result.PushReplySeen;
                push.Resumed = tE;
            }
            // 诊断累计（每次调用一次）
            if (_diagEnabled)
            {
                Interlocked.Increment(ref RpcDiag.Calls);
                Interlocked.Add(ref RpcDiag.ConnectTicks, tB - tA);
                Interlocked.Add(ref RpcDiag.BuildTicks, tC - tB);
                Interlocked.Add(ref RpcDiag.SendTicks, tD - tC);
                Interlocked.Add(ref RpcDiag.WaitTicks, tE - tD);
                Interlocked.Add(ref RpcDiag.PayloadBytes, env.Payload?.Length ?? 0);
                long waitTicks = tE - tD;
                if (waitTicks > Interlocked.Read(ref RpcDiag.MaxWaitTicks))
                    Interlocked.Exchange(ref RpcDiag.MaxWaitTicks, waitTicks);
            }
            return result;
        }
        finally
        {
            if (waiter != null) conn.Pending.TryRemove(env.RequestId, out _);
        }
    }

    /// <summary>
    /// 序列化请求体。返回 null 表示编码失败或超过 <see cref="MaxPayloadBytes"/>。
    /// </summary>
    private byte[] Serialize(IMessage msg, out int payloadBytes)
    {
        payloadBytes = 0;

        var buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int n = _codec.Encode(Msg.RpcEnvelopeId, 0, Channel.Reliable, msg, buf);

            // Codec 约定：-1 = 目标缓冲不足；16 = 只有帧头（合法的"空消息"，protobuf 全默认值）
            if (n < FrameHeader.Size) return null;
            if (n == FrameHeader.Size) return Array.Empty<byte>();

            payloadBytes = n - FrameHeader.Size;
            if (payloadBytes > MaxPayloadBytes) return null;

            var payload = new byte[payloadBytes];
            Buffer.BlockCopy(buf, FrameHeader.Size, payload, 0, payloadBytes);
            return payload;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    // ================================================================
    //  连接
    // ================================================================

    private Task<Connection> ConnectAsync(CancellationToken ct)
    {
        lock (_connectGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection != null) return Task.FromResult(_connection);
            // 调用方超时只取消自己的等待，不能终止其他请求共用的建连。
            if (_connecting == null || _connecting.IsCompleted)
                _connecting = Task.Run(OpenAsync);
            return _connecting.WaitAsync(ct);
        }
    }

    private async Task<Connection> OpenAsync()
    {
        string host = _hostOverride;
        int port = _portOverride;
        if (host == null && !RedisServiceRegistry.TryResolve(_service, out host, out port)
            && !ServiceRegistry.TryResolve(_service, out host, out port))
            throw new IOException($"Service {_service} is not registered");

        var conn = new Connection();
        try
        {
            using var cts = new CancellationTokenSource(SendTimeoutMs);
            await conn.Socket.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            lock (_connectGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _connection = conn;
            }
            _ = ReceiveLoopAsync(conn);
            return conn;
        }
        catch
        {
            conn.Socket.Dispose();
            throw;
        }
    }

    private async Task ReceiveLoopAsync(Connection conn)
    {
        var socket = conn.Socket;
        var buf = new byte[64 * 1024];
        int len = 0;

        try
        {
            while (socket.Connected)
            {
                int n = await socket.ReceiveAsync(buf.AsMemory(len), SocketFlags.None).ConfigureAwait(false);
                if (n <= 0) break;
                len += n;

                int offset = 0;
                while (len - offset >= FrameHeader.Size)
                {
                    var span = buf.AsSpan(offset, len - offset);
                    if (!FrameHeader.TryRead(span, out var header)) return;

                    int total = (int)header.Length;
                    if (span.Length < total) break;

                    long readAt = _diagEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    var resp = _codec.Decode(in header, span.Slice(FrameHeader.Size, total - FrameHeader.Size)) as RpcEnvelope;
                    offset += total;

                    if (resp != null && conn.Pending.TryRemove(resp.RequestId, out var tcs))
                    {
                        if (_diagEnabled)
                        {
                            resp.PushReadAt = readAt;
                            resp.PushReplySeen = System.Diagnostics.Stopwatch.GetTimestamp();
                        }
                        tcs.TrySetResult(resp);
                    }
                }

                if (offset > 0)
                {
                    int remain = len - offset;
                    if (remain > 0) Buffer.BlockCopy(buf, offset, buf, 0, remain);
                    len = remain;
                }
            }
        }
        catch (Exception ex)
        {
            RpcLog.Debug($"[rpc] {_service} 接收循环结束：{ex.Message}");
        }
        finally { Disconnect(conn); }
    }

    private void Disconnect(Connection conn)
    {
        lock (_connectGate)
        {
            if (ReferenceEquals(_connection, conn)) _connection = null;
        }
        conn.Socket.Dispose();
        foreach (var kv in conn.Pending)
            if (conn.Pending.TryRemove(kv.Key, out var waiter))
                waiter.TrySetResult(new RpcEnvelope { Code = 502, Error = "disconnected", RequestId = kv.Key });
    }

    private async Task SendAsync(Connection conn, RpcEnvelope env, long deadline, CancellationToken ct, PushProgress push)
    {
        await conn.SendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (push != null) push.Acquired = System.Diagnostics.Stopwatch.GetTimestamp();
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw new OperationCanceledException(ct);
            env.QueueBudgetMs = (int)remaining;
            var scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                int n = _codec.Encode(Msg.RpcEnvelopeId, 0, Channel.Reliable, env, scratch);
                if (n <= 0) throw new InvalidOperationException("encode failed");
                ct.ThrowIfCancellationRequested();
                try
                {
                    int offset = 0;
                    if (push != null) push.WriteAttempted = true;
                    while (offset < n)
                    {
                        int sent = await conn.Socket.SendAsync(scratch.AsMemory(offset, n - offset), SocketFlags.None, ct)
                            .ConfigureAwait(false);
                        if (sent <= 0) throw new IOException("send returned 0");
                        offset += sent;
                    }
                }
                catch
                {
                    // 半帧写入后无法继续复用字节流。
                    Disconnect(conn);
                    throw;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(scratch); }
        }
        finally { conn.SendLock.Release(); }
    }

    public void Dispose()
    {
        Connection conn;
        lock (_connectGate)
        {
            _disposed = true;
            conn = _connection;
        }
        if (conn != null) Disconnect(conn);
    }
}
