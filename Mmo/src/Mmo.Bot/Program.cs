using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Bot;

/// <summary>
/// M1 无头客户端：登录 → 选角 → 进场景 → 走动 → 统计收到的消息。
/// 用法：<c>Mmo.Bot [httpPort] [name] [moveIntervalMs] [seconds]</c>
/// </summary>
internal static class Program
{
    private static readonly MessageRegistry Registry = MessageRegistry.CreateDefault();
    private static readonly ProtobufNetCodec Codec = new(Registry);

    private static readonly Counters Stats = new();

    /// <summary>等角色列表回来，避免用"账号 id 猜角色 id"。</summary>
    private static TaskCompletionSource<ResPlayerList> _listTcs;

    private sealed class Counters
    {
        public long RecvTotal;
        public long MoveTo;
        public long EntityEnter;
        public long EntityLeave;
        public long SyncStatus;
        public long EnterAoi;
        public long Heartbeat;
        public long Errors;
    }

    private static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        int httpPort = args.Length > 0 ? int.Parse(args[0]) : 8080;
        string name = args.Length > 1 ? args[1] : "bot";
        int moveIntervalMs = args.Length > 2 ? int.Parse(args[2]) : 500;
        int seconds = args.Length > 3 ? int.Parse(args[3]) : 20;
        int radius = args.Length > 4 ? int.Parse(args[4]) : 120;   // 活动半径，让多个 bot 有机会互相看见

        Console.WriteLine($"[bot] 登录中 http://127.0.0.1:{httpPort} name={name}");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        // ---------- 1) HTTP 登录 ----------
        var loginBody = JsonSerializer.Serialize(new { name });
        var loginResp = await http.PostAsync(
            $"http://127.0.0.1:{httpPort}/login",
            new StringContent(loginBody, Encoding.UTF8, "application/json")).ConfigureAwait(false);

        var loginJson = await loginResp.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var loginDoc = JsonDocument.Parse(loginJson);
        long accountId = loginDoc.RootElement.GetProperty("accountId").GetInt64();
        string token = loginDoc.RootElement.GetProperty("token").GetString();
        Console.WriteLine($"[bot] 登录成功 accountId={accountId}");

        // ---------- 2) 取网关地址 ----------
        var enterResp = await http.PostAsync(
            $"http://127.0.0.1:{httpPort}/enter",
            new StringContent(JsonSerializer.Serialize(new { token }), Encoding.UTF8, "application/json"))
            .ConfigureAwait(false);
        var enterJson = await enterResp.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var enterDoc = JsonDocument.Parse(enterJson);
        string host = enterDoc.RootElement.GetProperty("host").GetString();
        int port = enterDoc.RootElement.GetProperty("port").GetInt32();
        Console.WriteLine($"[bot] 网关 {host}:{port}");

        // ---------- 3) TCP 连接 ----------
        using var client = new TcpClient();
        await client.ConnectAsync(host, port).ConfigureAwait(false);
        client.NoDelay = true;
        var stream = client.GetStream();
        Console.WriteLine("[bot] TCP 已连接");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var recvTask = Task.Run(() => ReceiveLoopAsync(stream, cts.Token));

        // ---------- 4) 鉴权 ----------
        await SendAsync(stream, Msg.ReqAuth, new ReqAuth { Token = token }).ConfigureAwait(false);
        await Task.Delay(300).ConfigureAwait(false);

        // ---------- 5) 选角 ----------
        _listTcs = new TaskCompletionSource<ResPlayerList>(TaskCreationOptions.RunContinuationsAsynchronously);
        await SendAsync(stream, Msg.ReqPlayerList, new ReqPlayerList()).ConfigureAwait(false);

        var listTask = await Task.WhenAny(_listTcs.Task, Task.Delay(3000)).ConfigureAwait(false);
        if (listTask != _listTcs.Task)
        {
            Console.WriteLine("[bot] 等角色列表超时");
            return 1;
        }

        var list = await _listTcs.Task.ConfigureAwait(false);
        if (list.Players == null || list.Players.Length == 0)
        {
            Console.WriteLine($"[bot] 没有角色 code={list.Code}");
            return 1;
        }

        long playerId = list.Players[0].PlayerId;
        Console.WriteLine($"[bot] 选中角色 {playerId}({list.Players[0].Name})");

        await SendAsync(stream, Msg.ReqSelectPlayer, new ReqSelectPlayer { PlayerId = playerId }).ConfigureAwait(false);
        await Task.Delay(300).ConfigureAwait(false);

        // ---------- 6) 进场景 ----------
        await SendAsync(stream, Msg.ReqEnterScene, new ReqEnterScene { MapId = 1 }).ConfigureAwait(false);
        await Task.Delay(800).ConfigureAwait(false);

        Console.WriteLine("[bot] 已进场景，开始走动");

        // ---------- 7) 走动 + 心跳 ----------
        var rng = new Random((int)(accountId & 0x7FFFFFFF));
        var hbTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(MmoConst.HeartbeatIntervalMs, cts.Token).ConfigureAwait(false); }
                catch { break; }
                await SendAsync(stream, Msg.ReqHeartbeat, new ReqHeartbeat
                {
                    ClientTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                }).ConfigureAwait(false);
            }
        });

        while (!cts.IsCancellationRequested)
        {
            // 在半径内随机取点，保证多个 bot 的活动区域重叠
            float x = (float)(rng.NextDouble() * radius * 2 - radius);
            float z = (float)(rng.NextDouble() * radius * 2 - radius);

            await SendAsync(stream, Msg.ReqMoveTo, new ReqMoveTo { X = x, Z = z }).ConfigureAwait(false);

            try { await Task.Delay(moveIntervalMs, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }

        try { cts.Cancel(); } catch { }
        try { await recvTask.ConfigureAwait(false); } catch { }

        Console.WriteLine("================ Bot 统计 ================");
        Console.WriteLine($"  收包总数      {Stats.RecvTotal}");
        Console.WriteLine($"  ResMoveTo     {Stats.MoveTo}   (别人在动)");
        Console.WriteLine($"  EntityEnter   {Stats.EntityEnter}");
        Console.WriteLine($"  EntityLeave   {Stats.EntityLeave}");
        Console.WriteLine($"  AOI 首帧      {Stats.EnterAoi}");
        Console.WriteLine($"  位置校正      {Stats.SyncStatus}");
        Console.WriteLine($"  心跳回包      {Stats.Heartbeat}");
        Console.WriteLine($"  错误          {Stats.Errors}");
        Console.WriteLine("==========================================");

        return Stats.Errors > 0 ? 1 : 0;
    }

    // ---------------------------------------------------------------- 收发

    private static async Task SendAsync(NetworkStream stream, uint msgId, IMessage msg)
    {
        var buf = new byte[FrameHeader.MaxFrameLength];
        int n = Codec.Encode(msgId, 0, Channel.Reliable, msg, buf);
        if (n <= 0)
        {
            Console.WriteLine($"[bot] encode 0x{msgId:X8} failed");
            return;
        }

        await stream.WriteAsync(buf.AsMemory(0, n)).ConfigureAwait(false);
    }

    private static async Task ReceiveLoopAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        int len = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await stream.ReadAsync(buf.AsMemory(len), ct).ConfigureAwait(false);
                if (n <= 0) break;
                len += n;

                int offset = 0;
                while (len - offset >= FrameHeader.Size)
                {
                    var span = buf.AsSpan(offset, len - offset);
                    if (!FrameHeader.TryRead(span, out var header)) { Stats.Errors++; return; }

                    int total = (int)header.Length;
                    if (span.Length < total) break;

                    OnFrame(in header, span.Slice(FrameHeader.Size, total - FrameHeader.Size));
                    offset += total;
                }

                if (offset > 0)
                {
                    int remain = len - offset;
                    if (remain > 0) Buffer.BlockCopy(buf, offset, buf, 0, remain);
                    len = remain;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[bot] recv error: {ex.Message}");
        }
    }

    private static void OnFrame(in FrameHeader header, ReadOnlySpan<byte> payload)
    {
        Stats.RecvTotal++;

        IMessage msg;
        try { msg = Codec.Decode(in header, payload); }
        catch (Exception ex)
        {
            Stats.Errors++;
            Console.WriteLine($"[bot] decode 0x{header.MsgId:X8} failed: {ex.Message}");
            return;
        }

        switch (msg)
        {
            case ResMoveTo m:
                Stats.MoveTo++;
                break;
            case ResEntityEnter _:
                Stats.EntityEnter++;
                break;
            case ResEntityLeave _:
                Stats.EntityLeave++;
                break;
            case ResEnterAOI m:
                Stats.EnterAoi++;
                Console.WriteLine($"[bot] AOI 首帧：视野内 {m.Entities?.Length ?? 0} 个实体");
                break;
            case ResSyncStatus _:
                Stats.SyncStatus++;
                break;
            case ResHeartbeat _:
                Stats.Heartbeat++;
                break;
            case ResAuth m:
                Console.WriteLine($"[bot] ResAuth code={m.Code} account={m.AccountId} {m.Message}");
                if (m.Code != 0) Stats.Errors++;
                break;
            case ResPlayerList m:
                _listTcs?.TrySetResult(m);
                break;
            case ResSelectPlayer m:
                Console.WriteLine($"[bot] 选角 code={m.Code} pid={m.Player?.PlayerId} hp={m.Hp}/{m.MaxHp}");
                if (m.Code != 0) Stats.Errors++;
                break;
            case ResEnterScene m:
                Console.WriteLine($"[bot] 进场景 code={m.Code} world={m.WorldId} scene={m.SceneId} pos=({m.X:F0},{m.Z:F0})");
                if (m.Code != 0) Stats.Errors++;
                break;
            case ResPlayerVitals m:
                Console.WriteLine($"[bot] 属性 HP {m.Hp}/{m.MaxHp} MP {m.Mp}/{m.MaxMp}");
                break;
            case NotifyKick m:
                Console.WriteLine($"[bot] 被踢：{m.Message}");
                Stats.Errors++;
                break;
        }
    }
}
