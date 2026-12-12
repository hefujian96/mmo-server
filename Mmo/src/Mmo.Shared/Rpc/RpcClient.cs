using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Mmo.Shared.Protocol;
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
/// ③ 写操作必须带 OpId（接收方去重）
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

    private readonly ConcurrentDictionary<long, TaskCompletionSource<RpcEnvelope>> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private Socket _socket;
    private long _reqId;
    private int _inFlight;
    private volatile bool _running;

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

    // ================================================================
    //  调用
    // ================================================================

    public async Task<RpcEnvelope> CallAsync(RpcMethod method, IMessage req,
                                             int timeoutMs = DefaultTimeoutMs,
                                             bool idempotent = false,
                                             string opId = null,
                                             string traceId = null,
                                             long sceneKey = 0, long sessionEpoch = 0)
    {
        if (Interlocked.Increment(ref _inFlight) > MaxInFlight)
        {
            Interlocked.Decrement(ref _inFlight);
            return new RpcEnvelope { Code = 503, Error = "in-flight limit" };
        }

        try
        {
            var resp = await CallOnceAsync(method, req, timeoutMs, opId, traceId, idempotent, sceneKey, sessionEpoch).ConfigureAwait(false);

            // 超时/断连 且 幂等 → 重试一次
            if (idempotent && resp != null && resp.Code == 504)
            {
                RpcLog.Warn($"[rpc] {_service}/{method} 超时，幂等重试一次");
                resp = await CallOnceAsync(method, req, timeoutMs, opId, traceId, idempotent, sceneKey, sessionEpoch).ConfigureAwait(false);
            }

            return resp ?? new RpcEnvelope { Code = 500, Error = "no response" };
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    /// <summary>
    /// **单向发送**：只保证"写进 socket"，不等响应。
    /// <para>
    /// 用于移动/施法/攻击/拾取/设目标/心跳/背压这类"只关心到达顺序"的高频指令：
    /// 服务端不回包，省掉每个请求一次序列化 + 一次 syscall。
    /// </para>
    /// <para>
    /// 顺序保证：<see cref="SendAsync"/> 内部持发送锁写完整个帧才返回，
    /// 调用方按队列顺序逐条 await，TCP 字节序 = 到达顺序。
    /// </para>
    /// </summary>
    public async Task<bool> PostAsync(RpcMethod method, IMessage req, int timeoutMs = DefaultTimeoutMs,
                                      string opId = null, string traceId = null, long sceneKey = 0, long sessionEpoch = 0)
    {
        try
        {
            if (!await EnsureConnectedAsync(timeoutMs).ConfigureAwait(false))
                return false;

            var payload = Serialize(req, out _);
            if (payload == null)
            {
                Interlocked.Increment(ref RpcDiag.PayloadOverflows);
                RpcLog.Error($"[rpc] {_service}/{method} 单向请求体超过单帧上限，拒绝发送", null);
                return false;
            }

            var env = new RpcEnvelope
            {
                RequestId = 0,                 // 单向：不注册 pending，也不会有响应
                Service = _service,
                Method = (int)method,
                Payload = payload,
                OpId = opId ?? "",
                TraceId = traceId ?? "",
                SceneKey = sceneKey,
                SessionEpoch = sessionEpoch,
                OneWay = true,
            };

            await SendAsync(env).ConfigureAwait(false);
            Interlocked.Increment(ref RpcDiag.OneWaySent);
            return true;
        }
        catch (Exception ex)
        {
            RpcLog.Warn($"[rpc] {_service}/{method} 单向发送失败：{ex.Message}");
            return false;
        }
    }

    private async Task<RpcEnvelope> CallOnceAsync(RpcMethod method, IMessage req, int timeoutMs, string opId, string traceId, bool idempotent, long sceneKey = 0, long sessionEpoch = 0)
    {
        long tA = System.Diagnostics.Stopwatch.GetTimestamp();

        if (!await EnsureConnectedAsync(timeoutMs).ConfigureAwait(false))
            return new RpcEnvelope { Code = 502, Error = "connect failed" };

        long tB = System.Diagnostics.Stopwatch.GetTimestamp();
        long id = Interlocked.Increment(ref _reqId);

        var tcs = new TaskCompletionSource<RpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        // 先序列化：超限必须显式失败，不能把空 payload 发出去让对端当成"空请求"
        var payload = Serialize(req, out _);
        if (payload == null)
        {
            _pending.TryRemove(id, out _);
            Interlocked.Increment(ref RpcDiag.PayloadOverflows);
            RpcLog.Error($"[rpc] {_service}/{method} 请求体超过单帧上限（>{MaxPayloadBytes}B 或序列化失败），拒绝发送", null);
            return new RpcEnvelope { Code = 413, Error = $"payload too large (>{MaxPayloadBytes}B)" };
        }

        var env = new RpcEnvelope
        {
            RequestId = id,
            Service = _service,
            Method = (int)method,
            Payload = payload,
            OpId = opId ?? "",
            TraceId = traceId ?? "",
            SceneKey = sceneKey,
            SessionEpoch = sessionEpoch,
            Idempotent = idempotent,
        };

        long tC = System.Diagnostics.Stopwatch.GetTimestamp();

        try
        {
            await SendAsync(env).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            RpcLog.Warn($"[rpc] {_service}/{method} 发送失败：{ex.Message}");
            return new RpcEnvelope { Code = 502, Error = ex.Message };
        }

        long tD = System.Diagnostics.Stopwatch.GetTimestamp();

        // 超时
        using var cts = new CancellationTokenSource(timeoutMs);
        var timeoutTask = Task.Delay(Timeout.Infinite, cts.Token);

        var done = await Task.WhenAny(tcs.Task, timeoutTask).ConfigureAwait(false);
        long tE = System.Diagnostics.Stopwatch.GetTimestamp();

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

        if (done == tcs.Task)
        {
            cts.Cancel();
            _pending.TryRemove(id, out _);
            return await tcs.Task.ConfigureAwait(false);
        }

        _pending.TryRemove(id, out _);
        return new RpcEnvelope { Code = 504, Error = "timeout" };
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

    private async Task<bool> EnsureConnectedAsync(int timeoutMs)
    {
        if (_socket != null && _running) return true;

        string host = _hostOverride;
        int port = _portOverride;

        // 按地址直连的客户端（ForEndpoint）跳过服务发现；
        // 按服务名的客户端先查 Redis（动态、带负载），失败再退回静态 services.json
        if (host == null)
        {
            if (!RedisServiceRegistry.TryResolve(_service, out host, out port)
                && !ServiceRegistry.TryResolve(_service, out host, out port))
            {
                RpcLog.Warn($"[rpc] 服务 {_service} 未注册");
                return false;
            }
        }

        try
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.NoDelay = true;

            using var cts = new CancellationTokenSource(timeoutMs);
            await socket.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);

            _socket = socket;
            _running = true;

            _ = Task.Run(ReceiveLoopAsync);
            return true;
        }
        catch (Exception ex)
        {
            RpcLog.Warn($"[rpc] 连接 {_service} @{host}:{port} 失败：{ex.Message}");
            return false;
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var socket = _socket;
        var buf = new byte[64 * 1024];
        int len = 0;

        try
        {
            while (_running && socket.Connected)
            {
                int n = await socket.ReceiveAsync(buf.AsMemory(len), SocketFlags.None).ConfigureAwait(false);
                if (n <= 0) break;
                len += n;

                int offset = 0;
                while (len - offset >= FrameHeader.Size)
                {
                    var span = buf.AsSpan(offset, len - offset);
                    if (!FrameHeader.TryRead(span, out var header)) { _running = false; return; }

                    int total = (int)header.Length;
                    if (span.Length < total) break;

                    var resp = _codec.Decode(in header, span.Slice(FrameHeader.Size, total - FrameHeader.Size)) as RpcEnvelope;
                    offset += total;

                    if (resp != null && _pending.TryRemove(resp.RequestId, out var tcs))
                        tcs.TrySetResult(resp);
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
        finally
        {
            _running = false;

            // 在途请求立即失败（不能永远挂着）
            foreach (var kv in _pending)
            {
                kv.Value.TrySetResult(new RpcEnvelope { Code = 502, Error = "disconnected", RequestId = kv.Key });
                _pending.TryRemove(kv.Key, out _);
            }
        }
    }

    private async Task SendAsync(RpcEnvelope env)
    {
        var scratch = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            int n = _codec.Encode(Msg.RpcEnvelopeId, 0, Channel.Reliable, env, scratch);
            if (n <= 0) throw new InvalidOperationException("encode failed");

            // 直接从池化缓冲发送，不再 new byte[n] 拷一份（每批 ~26KB，800 批/秒）
            if (!await _sendLock.WaitAsync(SendTimeoutMs).ConfigureAwait(false))
                throw new TimeoutException("send lock timeout");

            try
            {
                var socket = _socket ?? throw new InvalidOperationException("not connected");

                using var cts = new CancellationTokenSource(SendTimeoutMs);
                int offset = 0;
                while (offset < n)
                {
                    int sent = await socket.SendAsync(scratch.AsMemory(offset, n - offset), SocketFlags.None, cts.Token)
                                             .ConfigureAwait(false);
                    if (sent <= 0) throw new IOException("send returned 0");
                    offset += sent;
                }
            }
            catch
            {
                // 发送卡住/失败后连接可能已经半帧，直接断开让下次调用重连
                _running = false;
                try { _socket?.Close(); } catch { }
                throw;
            }
            finally
            {
                _sendLock.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _socket?.Close(); } catch { }
    }
}
