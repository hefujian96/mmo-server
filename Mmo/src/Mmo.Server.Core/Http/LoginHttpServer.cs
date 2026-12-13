using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Server.Core.Auth;
using Mmo.Server.Core.Base;

namespace Mmo.Server.Core.Http;

/// <summary>
/// 极简 HTTP/1.1 登录服（Connection: close）。
/// <para>
/// 为什么不用 ASP.NET Core：只要两三个接口，手写 100 行更轻；
/// 也不用 HttpListener（需要 urlacl 权限）。
/// </para>
/// </summary>
public sealed class LoginHttpServer
{
    private readonly IPlayerStore _store;
    private readonly TokenService _tokens;
    private readonly int _port;
    private readonly Func<bool> _ready;

    /// <summary>
    /// 每次 /enter 时调用，返回当前该分配的网关地址。
    /// <para>做成委托而不是构造时定死：登录服要按 Redis 里的实时负载挑最闲的网关。</para>
    /// </summary>
    private readonly Func<(string host, int port)> _pickGateway;

    private TcpListener _listener;
    private CancellationTokenSource _cts;

    public LoginHttpServer(IPlayerStore store, TokenService tokens,
                           int port, Func<(string host, int port)> pickGateway, Func<bool> ready = null)
    {
        _store = store;
        _tokens = tokens;
        _port = port;
        _pickGateway = pickGateway;
        _ready = ready;
    }

    public int Port => _port;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Any, _port);

        // Linux 上必须设 SO_REUSEADDR：否则服务重启时，8080 端口上还留着
        // TIME_WAIT 的连接，bind 会直接失败（Address already in use）。
        // 注意 Windows 语义不同（它允许"抢占"已绑定端口），但两边都受益于快速重启。
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

        // backlog 从 64 提到 512：开服登录风暴时 64 的 accept 队列会溢出，
        // 多余的 SYN 被内核丢弃，客户端表现为"连接被拒绝"。
        _listener.Start(1024);
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        Log.Info($"[http] login server on 0.0.0.0:{_port}");
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) Log.Error("[http] accept failed", ex);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct));
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                stream.ReadTimeout = 5000;

                var (method, path, body) = await ReadRequestAsync(stream, ct).ConfigureAwait(false);
                if (method == null) return;

                if (method == "GET" && path is "/live" or "/ready")
                {
                    bool ok = path == "/live" || _ready?.Invoke() == true;
                    await WriteResponseAsync(stream, Json(new { ok }), ct, ok).ConfigureAwait(false);
                    return;
                }
                string response = await RouteAsync(method, path, body).ConfigureAwait(false);
                await WriteResponseAsync(stream, response, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug($"[http] client error: {ex.Message}");
            }
        }
    }

    // ---------------------------------------------------------------- 路由

    private async Task<string> RouteAsync(string method, string path, string body)
    {
        try
        {
            if (method == "GET" && path.StartsWith("/health"))
            {
                return Json(new
                {
                    ok = true,
                    accounts = _store.AccountCount,
                    players = _store.PlayerCount,
                    uptimeSec = (int)Log.Uptime.TotalSeconds,
                });
            }

            if (method == "POST" && path.StartsWith("/login"))
            {
                string name = "guest";
                if (!string.IsNullOrEmpty(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("name", out var n)) name = n.GetString();
                }

                if (string.IsNullOrWhiteSpace(name)) name = "guest";

                var (acc, created) = await _store.GetOrCreateAccountAsync(name).ConfigureAwait(false);
                string token = _tokens.Issue(acc.AccountId);

                Log.Info($"[http] login account={acc.AccountId} name={name} created={created}");

                return Json(new
                {
                    code = 0,
                    accountId = acc.AccountId,
                    name = acc.Name,
                    token,
                    created,
                });
            }

            if (method == "POST" && path.StartsWith("/enter"))
            {
                string token = null;
                if (!string.IsNullOrEmpty(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("token", out var t)) token = t.GetString();
                }

                if (!_tokens.TryVerify(token, out _, out string err))
                    return Json(new { code = 1002, message = err ?? "bad token" });

                // 由调用方注入的选择器决定分到哪台网关（登录服独立进程后，
                // 它按 Redis 里的实时负载挑最闲的一台，Redis 不可用时退回静态配置）。
                var (host, port) = _pickGateway();

                return Json(new
                {
                    code = 0,
                    host,
                    port,
                });
            }

            return Json(new { code = 404, message = "not found" });
        }
        catch (Exception ex)
        {
            Log.Error("[http] route failed", ex);
            return Json(new { code = 500, message = ex.Message });
        }
    }

    // ---------------------------------------------------------------- HTTP 最小实现

    private static async Task<(string method, string path, string body)> ReadRequestAsync(
        NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int len = 0;

        // 1) 读到 header 结束
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            if (len >= buffer.Length) return (null, null, null);

            int n = await stream.ReadAsync(buffer.AsMemory(len), ct).ConfigureAwait(false);
            if (n <= 0) return (null, null, null);
            len += n;

            headerEnd = IndexOfCrLfCrLf(buffer, len);
        }

        string headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0) return (null, null, null);

        var first = lines[0].Split(' ');
        if (first.Length < 2) return (null, null, null);

        string method = first[0];
        string path = first[1];

        int contentLength = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            if (lines[i].AsSpan(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                int.TryParse(lines[i].AsSpan(colon + 1).Trim(), out contentLength);
        }

        // 2) 读 body
        int bodyStart = headerEnd + 4;
        var bodyBuf = new byte[Math.Max(contentLength, 0)];
        int copied = Math.Min(len - bodyStart, contentLength);
        if (copied > 0) Buffer.BlockCopy(buffer, bodyStart, bodyBuf, 0, copied);

        while (copied < contentLength)
        {
            int n = await stream.ReadAsync(bodyBuf.AsMemory(copied), ct).ConfigureAwait(false);
            if (n <= 0) break;
            copied += n;
        }

        return (method, path, Encoding.UTF8.GetString(bodyBuf, 0, copied));
    }

    private static int IndexOfCrLfCrLf(byte[] buf, int len)
    {
        for (int i = 0; i + 3 < len; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, string json, CancellationToken ct, bool available = true)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var head = Encoding.ASCII.GetBytes(
            (available ? "HTTP/1.1 200 OK\r\n" : "HTTP/1.1 503 Service Unavailable\r\n") +
            "Cache-Control: no-store\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n");

        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string Json(object o) => JsonSerializer.Serialize(o);
}
