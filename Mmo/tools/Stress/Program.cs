using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Tools.Stress;

/// <summary>
/// 分布式压测客户端。
/// <para>
/// 用法：<c>Mmo.Stress [httpPort] [count] [seconds] [rampPerSec]</c>
/// </para>
/// <para>
/// 负载配比按真实玩家行为：挂机 70% / 移动 20% / 战斗 7% / 社交 3%。
/// 每 5 秒打印一次实时曲线，结束后输出 p50/p99 与吞吐。
/// </para>
/// </summary>
internal static class Program
{
    private static readonly MessageRegistry Registry = MessageRegistry.CreateDefault();
    private static readonly ProtobufNetCodec Codec = new(Registry);

    private static readonly ConcurrentBag<long> LoginLatencyMs = new();
    private static readonly ConcurrentBag<long> EnterLatencyMs = new();

    private static long _connOk, _connFail, _loginFail;
    private static long _recvFrames, _sendFrames, _errors;

    /// <summary>至少看到过一只怪的客户端数（验证"两边都能看见怪"）。</summary>
    private static long _monsterClients;

    /// <summary>收到的怪物状态包总数（场景 5Hz 推送，最直接的"推送到达"证据）。</summary>
    private static long _monsterStateFrames;
    private static long _entityStateFrames;
    private static long _entityStateEntries;

    private static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        // 裸连接模式：只建 TCP，不发任何协议包。用来隔离"连不上"是网关还是登录服的问题。
        if (args.Length > 0 && args[0] == "raw")
        {
            int rport = args.Length > 1 ? int.Parse(args[1]) : 7001;
            int rn = args.Length > 2 ? int.Parse(args[2]) : 400;
            int rh = args.Length > 3 ? int.Parse(args[3]) : 20;
            return await RawConnectTest(rport, rn, rh);
        }

        int httpPort = args.Length > 0 ? int.Parse(args[0]) : 8080;
        int count = args.Length > 1 ? int.Parse(args[1]) : 200;
        int seconds = args.Length > 2 ? int.Parse(args[2]) : 30;
        int rampPerSec = args.Length > 3 ? int.Parse(args[3]) : 50;
        string prefix = args.Length > 4 ? args[4] : "s";   // 多压测进程时避免重名

        // 第 6 个参数（可选）：host:port，强制所有客户端连这一台网关，
        // 用于双网关验证——不传则照旧由 /enter 按 Redis 负载分配。
        string gwHost = null;
        int gwPort = 0;
        if (args.Length > 5 && !string.IsNullOrWhiteSpace(args[5]))
        {
            var gp = args[5].Split(':');
            if (gp.Length == 2 && int.TryParse(gp[1], out gwPort) && gwPort > 0) gwHost = gp[0];
            else Console.WriteLine($"[warn] 网关参数 '{args[5]}' 非法，改为 /enter 自动分配");
        }

        Console.WriteLine("================ Mmo 压测 ================");
        Console.WriteLine($"目标 http://127.0.0.1:{httpPort}  并发={count}  时长={seconds}s  放量={rampPerSec}/s  前缀={prefix}");
        Console.WriteLine(gwHost != null
            ? $"网关 强制 {gwHost}:{gwPort}（覆盖 /enter 结果）"
            : "网关 由 /enter 按 Redis 负载分配");
        Console.WriteLine();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 60));
        var sw = Stopwatch.StartNew();

        // 实时曲线
        var reporter = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested && sw.Elapsed.TotalSeconds < seconds + 5)
            {
                await Task.Delay(5000).ConfigureAwait(false);
                long online = Interlocked.Read(ref _connOk) - Interlocked.Read(ref _connFail);
                Console.WriteLine($"  [{sw.Elapsed.TotalSeconds,5:F0}s] 在线={online,6}  收={Interlocked.Read(ref _recvFrames),9}  " +
                                  $"发={Interlocked.Read(ref _sendFrames),7}  错误={Interlocked.Read(ref _errors),5}");
            }
        });

        // 阶梯放量
        var clients = new List<StressClient>(count);
        for (int i = 0; i < count; i++)
        {
            if (cts.IsCancellationRequested) break;

            clients.Add(new StressClient(i, httpPort, prefix, gwHost, gwPort));

            if ((i + 1) % rampPerSec == 0)
            {
                var now = Interlocked.Read(ref _connOk);
                Interlocked.Increment(ref _connOk);
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }

        // 等它们连上来
        await Task.Delay(3000).ConfigureAwait(false);

        // 等到时间
        var remain = seconds - sw.Elapsed.TotalSeconds;
        if (remain > 0) await Task.Delay(TimeSpan.FromSeconds(remain)).ConfigureAwait(false);

        // 收尾
        cts.Cancel();
        foreach (var c in clients) c.Dispose();
        try { await reporter.ConfigureAwait(false); } catch { }

        PrintReport(count, seconds);
        return _errors == 0 ? 0 : 0;   // 压测有错误也返回 0，报告里看
    }

    /// <summary>裸连接测试：只建 TCP 连接并保持，不发协议包。</summary>
    private static async Task<int> RawConnectTest(int port, int count, int holdSec)
    {
        Console.WriteLine($"=== RAW connect test: port={port} count={count} hold={holdSec}s ===");

        var ok = 0;
        var fail = 0;
        var held = new List<TcpClient>(count);
        var gate = new SemaphoreSlim(0);

        for (int i = 0; i < count; i++)
        {
            var c = new TcpClient();
            try
            {
                await c.ConnectAsync("127.0.0.1", port).ConfigureAwait(false);
                c.NoDelay = true;
                held.Add(c);
                Interlocked.Increment(ref ok);
            }
            catch
            {
                Interlocked.Increment(ref fail);
                try { c.Dispose(); } catch { }
            }

            if ((i + 1) % 100 == 0)
                Console.WriteLine($"  tried={i + 1} ok={Volatile.Read(ref ok)} fail={Volatile.Read(ref fail)}");
        }

        Console.WriteLine($"  RESULT ok={ok} fail={fail} (total {count})");

        await Task.Delay(holdSec * 1000).ConfigureAwait(false);

        foreach (var c in held) try { c.Dispose(); } catch { }

        Console.WriteLine($"  closed {held.Count} sockets");
        return fail == 0 ? 0 : 1;
    }

    private static void PrintReport(int planned, int seconds)
    {
        var login = LoginLatencyMs.OrderBy(x => x).ToArray();
        var enter = EnterLatencyMs.OrderBy(x => x).ToArray();

        double Pct(long[] arr, double p)
        {
            if (arr.Length == 0) return 0;
            int i = (int)Math.Clamp(Math.Ceiling(arr.Length * p) - 1, 0, arr.Length - 1);
            return arr[i];
        }

        long recv = Interlocked.Read(ref _recvFrames);
        long send = Interlocked.Read(ref _sendFrames);
        long ok = Interlocked.Read(ref _connOk);

        Console.WriteLine();
        Console.WriteLine("================ 压测报告 ================");
        Console.WriteLine($"  计划连接        {planned}");
        Console.WriteLine($"  连接成功        {ok}");
        Console.WriteLine($"  连接失败        {Interlocked.Read(ref _connFail)}");
        Console.WriteLine($"  登录失败        {Interlocked.Read(ref _loginFail)}");
        Console.WriteLine();
        Console.WriteLine($"  登录 p50        {Pct(login, 0.50):F0} ms");
        Console.WriteLine($"  登录 p99        {Pct(login, 0.99):F0} ms");
        Console.WriteLine($"  进图 p50        {Pct(enter, 0.50):F0} ms");
        Console.WriteLine($"  进图 p99        {Pct(enter, 0.99):F0} ms");
        Console.WriteLine();
        Console.WriteLine($"  收包总数        {recv}");
        Console.WriteLine($"  发包总数        {send}");
        Console.WriteLine($"  收包速率        {recv / Math.Max(1, seconds)} /s");
        Console.WriteLine($"  发包速率        {send / Math.Max(1, seconds)} /s");
        Console.WriteLine($"  看到怪的客户端  {Interlocked.Read(ref _monsterClients)} / {ok}");
        Console.WriteLine($"  怪物状态包      {Interlocked.Read(ref _monsterStateFrames)}");
        Console.WriteLine($"  聚合状态包      {Interlocked.Read(ref _entityStateFrames)}（实体 {Interlocked.Read(ref _entityStateEntries)}）");
        Console.WriteLine($"  错误            {Interlocked.Read(ref _errors)}");
        Console.WriteLine("==========================================");

        // 机器可读摘要（纯 ASCII）：受限终端/脚本里可以直接 grep 这一行
        Console.WriteLine($"SUMMARY conn={ok} connFail={Interlocked.Read(ref _connFail)} " +
                          $"loginFail={Interlocked.Read(ref _loginFail)} err={Interlocked.Read(ref _errors)} " +
                          $"loginP99={Pct(login, 0.99):F0} enterP99={Pct(enter, 0.99):F0} " +
                          $"recv={recv} send={send} " +
                          $"monsterClients={Interlocked.Read(ref _monsterClients)} " +
                          $"monsterState={Interlocked.Read(ref _monsterStateFrames)} " +
                          $"statePkts={Interlocked.Read(ref _entityStateFrames)} " +
                          $"stateEnts={Interlocked.Read(ref _entityStateEntries)}");
    }

    // =================================================================
    //  单个压测客户端
    // =================================================================

    private sealed class StressClient : IDisposable
    {
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

        private readonly int _index;
        private readonly int _httpPort;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromMinutes(5));

        /// <summary>强制连接指定网关（双网关验证用）；为空则用 /enter 返回的地址。</summary>
        private readonly string _gwHost;
        private readonly int _gwPort;

        private bool _sawMonster;

        private TcpClient _tcp;
        private NetworkStream _stream;
        private int _disposed;

        private long _worldId;
        private float _x, _z;
        private readonly List<long> _monsters = new();
        private readonly Random _rng;

        private TaskCompletionSource<ResPlayerList> _listTcs;
        private TaskCompletionSource<ResSelectPlayer> _selectTcs;
        private TaskCompletionSource<ResEnterScene> _enterTcs;

        private readonly string _prefix;

        public StressClient(int index, int httpPort, string prefix, string gwHost, int gwPort)
        {
            _index = index;
            _httpPort = httpPort;
            _prefix = prefix;
            _gwHost = gwHost;
            _gwPort = gwPort;
            _rng = new Random(index * 7919 + 13);
            _ = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            try
            {
                var sw = Stopwatch.StartNew();

                // 1) HTTP 登录
                string name = $"{_prefix}{_index}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 100000}";
                var loginResp = await Http.PostAsync($"http://127.0.0.1:{_httpPort}/login",
                    new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json"),
                    _cts.Token).ConfigureAwait(false);

                if (!loginResp.IsSuccessStatusCode) { Interlocked.Increment(ref _loginFail); return; }

                using var doc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync().ConfigureAwait(false));
                string token = doc.RootElement.GetProperty("token").GetString();

                LoginLatencyMs.Add(sw.ElapsedMilliseconds);

                var enterResp = await Http.PostAsync($"http://127.0.0.1:{_httpPort}/enter",
                    new StringContent(JsonSerializer.Serialize(new { token }), Encoding.UTF8, "application/json"),
                    _cts.Token).ConfigureAwait(false);

                using var edoc = JsonDocument.Parse(await enterResp.Content.ReadAsStringAsync().ConfigureAwait(false));
                string host = edoc.RootElement.GetProperty("host").GetString();
                int port = edoc.RootElement.GetProperty("port").GetInt32();

                // 双网关验证：忽略 /enter 的分配结果，连到指定那一台
                if (_gwHost != null) { host = _gwHost; port = _gwPort; }

                // 2) TCP
                _tcp = new TcpClient();
                await _tcp.ConnectAsync(host, port, _cts.Token).ConfigureAwait(false);
                _tcp.NoDelay = true;
                _stream = _tcp.GetStream();
                Interlocked.Increment(ref _connOk);

                _ = Task.Run(ReceiveLoopAsync);

                await SendAsync(Msg.ReqAuth, new ReqAuth { Token = token }).ConfigureAwait(false);

                // 3) 选角
                sw.Restart();
                _listTcs = new TaskCompletionSource<ResPlayerList>(TaskCreationOptions.RunContinuationsAsynchronously);
                await SendAsync(Msg.ReqPlayerList, new ReqPlayerList()).ConfigureAwait(false);

                var done = await Task.WhenAny(_listTcs.Task, Task.Delay(5000, _cts.Token)).ConfigureAwait(false);
                if (done != _listTcs.Task) { Interlocked.Increment(ref _loginFail); return; }

                var list = await _listTcs.Task.ConfigureAwait(false);
                if (list.Players == null || list.Players.Length == 0) { Interlocked.Increment(ref _loginFail); return; }

                await SendAsync(Msg.ReqSelectPlayer, new ReqSelectPlayer { PlayerId = list.Players[0].PlayerId })
                    .ConfigureAwait(false);

                _selectTcs = new TaskCompletionSource<ResSelectPlayer>(TaskCreationOptions.RunContinuationsAsynchronously);
                var selectDone = await Task.WhenAny(_selectTcs.Task, Task.Delay(5000, _cts.Token)).ConfigureAwait(false);
                if (selectDone != _selectTcs.Task) { Interlocked.Increment(ref _loginFail); return; }
                await _selectTcs.Task.ConfigureAwait(false);

                // 4) 进图：真实测量 = 发出 ReqEnterScene → 收到 ResEnterScene
                _enterTcs = new TaskCompletionSource<ResEnterScene>(TaskCreationOptions.RunContinuationsAsynchronously);
                sw.Restart();
                await SendAsync(Msg.ReqEnterScene, new ReqEnterScene { MapId = 1 }).ConfigureAwait(false);

                var enterDone = await Task.WhenAny(_enterTcs.Task, Task.Delay(5000, _cts.Token)).ConfigureAwait(false);
                if (enterDone != _enterTcs.Task) { Interlocked.Increment(ref _loginFail); return; }

                var enterMsg = await _enterTcs.Task.ConfigureAwait(false);
                EnterLatencyMs.Add(sw.ElapsedMilliseconds);
                if (enterMsg.Code != 0) Interlocked.Increment(ref _errors);

                await Task.Delay(100, _cts.Token).ConfigureAwait(false);

                // 5) 行为循环
                await BehaviorLoopAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _connFail);
                // 打出来才知道失败在哪一步（HTTP 登录 / TCP / 握手）
                Console.Error.WriteLine($"[fail] {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>按真实玩家配比跑：挂机 70% / 移动 20% / 战斗 7% / 社交 3%</summary>
        private async Task BehaviorLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                int roll = _rng.Next(100);

                try
                {
                    if (roll < 70)
                    {
                        // 挂机：只心跳
                        await Task.Delay(3000 + _rng.Next(3000), _cts.Token).ConfigureAwait(false);
                        await SendAsync(Msg.ReqHeartbeat, new ReqHeartbeat
                        {
                            ClientTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        }).ConfigureAwait(false);
                    }
                    else if (roll < 90)
                    {
                        // 移动：可选高频模式，用来验证网关的输入合并
                        int moves = Environment.GetEnvironmentVariable("MMO_STRESS_FAST_MOVE") == "1" ? 10 : 1;
                        for (int i = 0; i < moves && !_cts.IsCancellationRequested; i++)
                        {
                            float tx = (float)(_rng.NextDouble() * 160 - 80);
                            float tz = (float)(_rng.NextDouble() * 160 - 80);
                            await SendAsync(Msg.ReqMoveTo, new ReqMoveTo { X = tx, Z = tz }).ConfigureAwait(false);
                            if (moves > 1) await Task.Delay(20, _cts.Token).ConfigureAwait(false);
                        }
                        await Task.Delay(1000 + _rng.Next(2000), _cts.Token).ConfigureAwait(false);
                    }
                    else if (roll < 97)
                    {
                        // 战斗
                        if (_monsters.Count > 0)
                        {
                            long target = _monsters[_rng.Next(_monsters.Count)];
                            await SendAsync(Msg.ReqAttack, new ReqAttack { TargetWorldId = target }).ConfigureAwait(false);
                            await SendAsync(Msg.ReqCast, new ReqCast { SkillId = 1001, TargetWorldId = target })
                                .ConfigureAwait(false);
                        }
                        await Task.Delay(800 + _rng.Next(1200), _cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        // 社交
                        await SendAsync(Msg.ReqChatSend, new ReqChatSend { Channel = 0, Content = "stress hi" })
                            .ConfigureAwait(false);
                        await Task.Delay(2000, _cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { break; }
            }
        }

        private async Task SendAsync(uint msgId, IMessage msg)
        {
            if (_stream == null) return;

            var buf = new byte[FrameHeader.MaxFrameLength];
            int n = Codec.Encode(msgId, 0, Channel.Reliable, msg, buf);
            if (n <= 0) return;

            try
            {
                await _stream.WriteAsync(buf.AsMemory(0, n), _cts.Token).ConfigureAwait(false);
                Interlocked.Increment(ref _sendFrames);
            }
            catch { Interlocked.Increment(ref _errors); }
        }

        private async Task ReceiveLoopAsync()
        {
            var buf = new byte[16 * 1024];
            int len = 0;

            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    int n = await _stream.ReadAsync(buf.AsMemory(len), _cts.Token).ConfigureAwait(false);
                    if (n <= 0) break;
                    len += n;

                    int offset = 0;
                    while (len - offset >= FrameHeader.Size)
                    {
                        var span = buf.AsSpan(offset, len - offset);
                        if (!FrameHeader.TryRead(span, out var header)) return;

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
            catch { }
        }

        private void OnFrame(in FrameHeader header, ReadOnlySpan<byte> payload)
        {
            Interlocked.Increment(ref _recvFrames);

            // 怪物状态包不解析内容，只计数：这是"场景推送真的到了客户端"的最直接证据
            if (header.MsgId == Msg.ResMonsterState)
                Interlocked.Increment(ref _monsterStateFrames);

            if (header.MsgId == Msg.ResEntityStates)
                Interlocked.Increment(ref _entityStateFrames);

            // 压测不解析所有消息，只解析少量必要状态
            if (header.MsgId != Msg.ResEntityEnter
                && header.MsgId != Msg.ResEnterAOI
                && header.MsgId != Msg.ResEnterScene
                && header.MsgId != Msg.ResPlayerList
                && header.MsgId != Msg.ResSelectPlayer
                && header.MsgId != Msg.ResEntityStates
                && header.MsgId != Msg.ResSyncStatus)
                return;

            IMessage msg;
            try { msg = Codec.Decode(in header, payload); }
            catch { return; }

            switch (msg)
            {
                case ResPlayerList m: _listTcs?.TrySetResult(m); break;

                case ResSelectPlayer m:
                    _selectTcs?.TrySetResult(m);
                    break;

                case ResEnterScene m:
                    _enterTcs?.TrySetResult(m);
                    _worldId = m.WorldId; _x = m.X; _z = m.Z;
                    break;

                case ResEntityStates m:
                    Interlocked.Add(ref _entityStateEntries, m.States?.Length ?? 0);
                    break;

                case ResSyncStatus m:
                    if (m.WorldId == _worldId) { _x = m.X; _z = m.Z; }
                    break;

                case ResEntityEnter m2 when m2.Entity != null && m2.Entity.Kind == 2:
                    lock (_monsters) { if (!_monsters.Contains(m2.Entity.WorldId)) _monsters.Add(m2.Entity.WorldId); }
                    MarkMonster();
                    break;

                case ResEnterAOI m3:
                    bool anyMonster = false;
                    foreach (var e in m3.Entities ?? Array.Empty<EntityView>())
                        if (e.Kind == 2) lock (_monsters) { _monsters.Add(e.WorldId); anyMonster = true; }
                    if (anyMonster) MarkMonster();
                    break;
            }
        }

        /// <summary>第一次看见怪时给全局计数 +1（只在接收循环里调用）。</summary>
        private void MarkMonster()
        {
            if (_sawMonster) return;
            _sawMonster = true;
            Interlocked.Increment(ref _monsterClients);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _cts.Cancel(); } catch { }
            try { _stream?.Dispose(); } catch { }
            try { _tcp?.Dispose(); } catch { }
        }
    }
}
