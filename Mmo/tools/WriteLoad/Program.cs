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
using Mmo.Shared.Rpc;

namespace Mmo.Tools.WriteLoad;

/// <summary>
/// 写路径压测：只打"会落库"的接口，测 Base/Data/MySQL 与各玩法服务的写吞吐。
/// <para>
/// 用法：<c>Mmo.WriteLoad [httpPort] [count] [seconds] [mode] [prefix] [basePort]</c>
/// <para>mode：<c>bid</c> 拍卖竞价（冻结/改价/退款） | <c>shop</c> 商城抢购（扣款/发货/订单）</para>
/// </para>
/// <para>
/// 准备阶段直接用 Base/Trade 的 RPC 造 50 个竞拍品（不算压测），
/// 压测阶段所有请求都走网关的真实客户端协议。
/// </para>
/// </summary>
internal static class Program
{
    private static readonly MessageRegistry Registry = MessageRegistry.CreateDefault();
    private static readonly ProtobufNetCodec Codec = new(Registry);

    private static async Task<int> Main(string[] args)
    {
        int httpPort = args.Length > 0 ? int.Parse(args[0]) : 8080;
        int count = args.Length > 1 ? int.Parse(args[1]) : 200;
        int seconds = args.Length > 2 ? int.Parse(args[2]) : 60;
        string mode = args.Length > 3 ? args[3] : "bid";
        string prefix = args.Length > 4 ? args[4] : "w";
        int basePort = args.Length > 5 ? int.Parse(args[5]) : 7201;
        int tradePort = args.Length > 6 ? int.Parse(args[6]) : 7205;

        Console.WriteLine($"[write] mode={mode} bots={count} seconds={seconds}");

        // ---- 建立客户端（并发握手，限 64 并发）----
        var clients = new List<WlClient>(count);
        using (var gate = new SemaphoreSlim(64))
        {
            var tasks = new List<Task>();
            for (int i = 0; i < count; i++)
            {
                int idx = i;
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        var c = new WlClient($"{prefix}{idx}", httpPort);
                        if (await c.ConnectAsync()) { lock (clients) clients.Add(c); }
                        else c.Dispose();
                    }
                    finally { gate.Release(); }
                }));
            }
            await Task.WhenAll(tasks);
        }

        if (clients.Count == 0) { Console.WriteLine("[x] 没有客户端连上"); return 2; }
        Console.WriteLine($"[write] connected={clients.Count}/{count}");

        // ---- 发种子金币（写路径的“入场券”，只在这一步直连 Base）----
        var baseRpc = RpcClient.ForEndpoint("base", "127.0.0.1", basePort);
        foreach (var c in clients)
        {
            try
            {
                await baseRpc.CallAsync(RpcMethod.AddCoin, new RpcAddCoinReq { Delta = 5_000_000_000, Reason = "writeload_seed" },
                    opId: RpcCodec.MakeOpId(c.PlayerId, 0, $"seed-{c.Name}"), timeoutMs: 8000).ConfigureAwait(false);
            }
            catch (Exception ex) { Console.WriteLine($"[warn] 发种子金币失败 {c.Name}: {ex.Message}"); }
        }

        // ---- 拍卖模式：造 50 个竞拍品 ----
        var auctionIds = new List<long>();
        if (mode == "bid")
        {
            // 独立卖家：不参与竞价，避免"不能买自己的"；造完就断
            var seller = new WlClient(prefix + "seller", httpPort);
            if (await seller.ConnectAsync())
            {
                await baseRpc.CallAsync(RpcMethod.AddCoin, new RpcAddCoinReq { Delta = 10_000_000, Reason = "writeload_seller" },
                    opId: RpcCodec.MakeOpId(seller.PlayerId, 0, "seed-seller"), timeoutMs: 8000).ConfigureAwait(false);
                auctionIds = await SeedAuctionsAsync(seller, basePort, tradePort, 50).ConfigureAwait(false);
            }
            seller.Dispose();
            if (auctionIds.Count == 0) { Console.WriteLine("[x] 拍卖准备失败"); return 2; }
            Console.WriteLine($"[write] auctions={auctionIds.Count}");
        }

        // ---- 压测 ----
        var duration = Stopwatch.StartNew();
        var stopAt = DateTime.UtcNow.AddSeconds(seconds);
        var stats = new ConcurrentDictionary<string, (long ok, long fail, long other)>();
        var latencies = new ConcurrentQueue<double>();

        await Task.WhenAll(clients.Select(c => Task.Run(() =>
            mode == "shop" ? ShopLoopAsync(c, stopAt, stats, latencies)
                           : BidLoopAsync(c, auctionIds, stopAt, stats, latencies)))).ConfigureAwait(false);

        duration.Stop();
        // ---- 汇总 ----
        long ok = 0, fail = 0, other = 0;
        foreach (var kv in stats.Values) { ok += kv.ok; fail += kv.fail; other += kv.other; }

        var lats = latencies.OrderBy(x => x).ToArray();
        double p50 = Pct(lats, 0.50), p99 = Pct(lats, 0.99);
        long total = ok + fail + other;
        long limited = clients.Sum(c => c.RateLimited);
        double measured = Math.Max(0.001, duration.Elapsed.TotalSeconds);
        double perSec = total / measured;
        double successPerSec = ok / measured;
        if (total != lats.LongLength) throw new InvalidOperationException("Latency sample count mismatch");

        Console.WriteLine("==========================================");
        Console.WriteLine($"  请求总数        {total}（{perSec:F0}/s）");
        Console.WriteLine($"  成功            {ok}（{successPerSec:F1}/s）");
        Console.WriteLine($"  业务失败        {fail}");
        Console.WriteLine($"  异常/超时       {other}");
        Console.WriteLine($"  延迟 P50/P99    {p50:F0}ms / {p99:F0}ms");
        Console.WriteLine("==========================================");
        Console.WriteLine($"SUMMARY mode={mode} bots={clients.Count} ok={ok} fail={fail} other={other} limited={limited} " +
                          $"ops={total} opsPerSec={perSec:F1} successPerSec={successPerSec:F1} " +
                          $"elapsedSec={measured:F3} samples={lats.Length} p50={p50:F0} p99={p99:F0}");

        foreach (var group in clients.SelectMany(c => c.Codes).GroupBy(p => p.Key).OrderBy(g => g.Key))
            Console.WriteLine($"RESPONSE mode={mode} code={group.Key} count={group.Sum(p => p.Value)}");
        foreach (var c in clients) c.Dispose();
        return ok > 0 ? 0 : 1;
    }

    private static double Pct(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        int i = (int)Math.Clamp((long)Math.Ceiling(sorted.Length * p) - 1, 0, sorted.Length - 1);
        return sorted[i];
    }

    // ---------------------------------------------------------------- 竞价

    private static async Task BidLoopAsync(WlClient c, List<long> ids, DateTime stopAt,
        ConcurrentDictionary<string, (long, long, long)> stats, ConcurrentQueue<double> lats)
    {
        if (ids.Count == 0) return;

        var nextPrice = new Dictionary<long, long>();
        foreach (var id in ids) nextPrice[id] = 1000;

        long ok = 0, fail = 0, other = 0;

        while (DateTime.UtcNow < stopAt)
        {
            // Bot 按拍品数取模，超过拍品数时会竞争同一件。
            long id = ids[c.Index % ids.Count];
            long price = nextPrice[id];

            var sw = Stopwatch.StartNew();
            ResAuctionBid resp = null;
            try
            {
                resp = await c.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid,
                    new ReqAuctionBid { AuctionId = id, Price = price }, 10000).ConfigureAwait(false);
            }
            catch (Exception) { /* 空响应在下方统一计一次异常。 */ }

            sw.Stop();
            lats.Enqueue(sw.Elapsed.TotalMilliseconds);
            c.RecordCode(resp?.Code);

            if (resp == null || resp.Code is ErrorCode.Timeout or ErrorCode.SystemErr or 502 or 504) other++;
            else if (resp.Code is ErrorCode.RateLimited or 503)
            {
                fail++;
                await c.BackoffAsync().ConfigureAwait(false);
            }
            else if (resp.Code == ErrorCode.Ok)
            {
                ok++;
                // 下一次至少要 MinNext；没给就自己 +5%
                nextPrice[id] = resp.MinNext > price ? resp.MinNext : (long)(price * 1.05) + 1;
            }
            else
            {
                fail++;
                if (resp.MinNext > price) nextPrice[id] = resp.MinNext;
                else nextPrice[id] = (long)(price * 1.05) + 1;
            }

            // 每 50 次顺手清一次邮件（覆盖 MailClaimAll 写路径；没有可领的也会读一次）
            if (resp?.Code == ErrorCode.Ok && ok % 50 == 0)
            {
                try { await c.CallAsync<ResMail>(Msg.ReqMailClaimAll, new ReqMailClaimAll(), 8000).ConfigureAwait(false); }
                catch { }
            }
        }

        stats[c.Name] = (ok, fail, other);
    }

    // ---------------------------------------------------------------- 商城抢购

    private static async Task ShopLoopAsync(WlClient c, DateTime stopAt,
        ConcurrentDictionary<string, (long, long, long)> stats, ConcurrentQueue<double> lats)
    {
        long ok = 0, fail = 0, other = 0;
        int bought = 0;

        while (DateTime.UtcNow < stopAt && bought < 20)   // shop.json 里 5009 的每日限购是 20
        {
            var sw = Stopwatch.StartNew();
            ResShopBuy resp = null;
            try
            {
                resp = await c.CallAsync<ResShopBuy>(Msg.ReqShopBuy,
                    new ReqShopBuy { Tid = 5009, Num = 1 }, 10000).ConfigureAwait(false);
            }
            catch (Exception) { /* 空响应在下方统一计一次异常。 */ }

            sw.Stop();
            lats.Enqueue(sw.Elapsed.TotalMilliseconds);
            c.RecordCode(resp?.Code);

            if (resp == null || resp.Code is ErrorCode.Timeout or ErrorCode.SystemErr or 502 or 504) other++;
            else if (resp.Code is ErrorCode.RateLimited or 503)
            {
                fail++;
                await c.BackoffAsync().ConfigureAwait(false);
            }
            else if (resp.Code == ErrorCode.Ok) { ok++; bought++; }
            else fail++;
        }

        stats[c.Name] = (ok, fail, other);
    }

    // ---------------------------------------------------------------- 造拍卖品

    private static async Task<List<long>> SeedAuctionsAsync(WlClient seller, int basePort, int tradePort, int n)
    {
        var ids = new List<long>();
        var baseRpc = RpcClient.ForEndpoint("base", "127.0.0.1", basePort);
        var tradeRpc = RpcClient.ForEndpoint("trade", "127.0.0.1", tradePort);

        for (int i = 0; i < n; i++)
        {
            try
            {
                // 1) 造一件物品（直接给到卖家背包）
                var addEnv = await baseRpc.CallAsync(RpcMethod.AddItem,
                    new RpcAddItemReq { Tid = 5004, Num = 1, Reason = "writeload_auction" },
                    opId: RpcCodec.MakeOpId(seller.PlayerId, 0, $"auction-item-{i}"), timeoutMs: 8000).ConfigureAwait(false);

                var ack = addEnv?.Payload != null ? RpcCodec.Deserialize<RpcAck>(addEnv.Payload) : null;
                if (ack == null || ack.Code != ErrorCode.Ok || ack.InstanceId == 0) continue;

                // 2) 通过 Trade 上架（竞价模式，起拍 1000，1 小时）
                var sellEnv = await tradeRpc.CallAsync(RpcMethod.AuctionSell,
                    new ReqAuctionSell
                    {
                        InstanceId = ack.InstanceId,
                        Price = 1000,
                        Tid = 5004,
                        Num = 1,
                        Mode = 1,
                        DurationSeconds = 3600,
                    },
                    opId: RpcCodec.MakeOpId(seller.PlayerId, 0, $"auction-sell-{i}"), timeoutMs: 8000).ConfigureAwait(false);

                var r = sellEnv?.Payload != null ? RpcCodec.Deserialize<ResAuction>(sellEnv.Payload) : null;
                if (r != null && r.Code == ErrorCode.Ok && r.AuctionId > 0) ids.Add(r.AuctionId);
            }
            catch (Exception ex) { Console.WriteLine($"[warn] 造拍卖品失败 #{i}: {ex.Message}"); }
        }

        return ids;
    }

    // ================================================================
    //  最小客户端：HTTP 登录 → TCP → 鉴权 → 选角（**不进场景**，聚焦写路径）
    // ================================================================

    private sealed class WlClient : IDisposable
    {
        // 每个机器人只有一个压测循环。邮件清理和预热不计入主请求。
        public readonly Dictionary<string, long> Codes = new();
        public void RecordCode(int? code)
        {
            var key = code?.ToString() ?? "no_reply";
            Codes[key] = Codes.GetValueOrDefault(key) + 1;
        }

        public long RateLimited { get; private set; }

        public async Task BackoffAsync()
        {
            RateLimited++;
            await Task.Delay((1000 + MmoConst.PacketsPerSecond - 1) / MmoConst.PacketsPerSecond).ConfigureAwait(false);
        }

        private static int _seq;
        private static readonly Dictionary<uint, uint> RespMap = new()
        {
            [Msg.ReqPlayerList] = Msg.ResPlayerList,
            [Msg.ReqSelectPlayer] = Msg.ResSelectPlayer,
            [Msg.ReqShopBuy] = Msg.ResShopBuy,
            [Msg.ReqAuctionSell] = Msg.ResAuctionSell,
            [Msg.ReqAuctionBid] = Msg.ResAuctionBid,
            [Msg.ReqAuctionList] = Msg.ResAuctionList,
            [Msg.ReqMailClaimAll] = Msg.ResMailClaimAll,
        };

        private readonly string _name;
        private readonly int _httpPort;

        private TcpClient _tcp;
        private NetworkStream _stream;
        private CancellationTokenSource _cts;

        private readonly ConcurrentDictionary<uint, TaskCompletionSource<IMessage>> _waiters = new();

        public int Index { get; }
        public long PlayerId { get; private set; }
        public string Name => _name;

        public WlClient(string name, int httpPort)
        {
            _name = name;
            _httpPort = httpPort;
            Index = Interlocked.Increment(ref _seq);
        }

        public async Task<bool> ConnectAsync()
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

            var loginResp = await http.PostAsync($"http://127.0.0.1:{_httpPort}/login",
                new StringContent(JsonSerializer.Serialize(new { name = _name }), Encoding.UTF8, "application/json"));
            using var loginDoc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
            string token = loginDoc.RootElement.GetProperty("token").GetString();

            var enterResp = await http.PostAsync($"http://127.0.0.1:{_httpPort}/enter",
                new StringContent(JsonSerializer.Serialize(new { token }), Encoding.UTF8, "application/json"));
            using var enterDoc = JsonDocument.Parse(await enterResp.Content.ReadAsStringAsync());
            string host = enterDoc.RootElement.GetProperty("host").GetString();
            int port = enterDoc.RootElement.GetProperty("port").GetInt32();

            _tcp = new TcpClient();
            await _tcp.ConnectAsync(host, port);
            _stream = _tcp.GetStream();
            _cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));

            Send(Msg.ReqAuth, new ReqAuth { Token = token });
            await Task.Delay(120).ConfigureAwait(false);

            var list = await CallAsync<ResPlayerList>(Msg.ReqPlayerList, new ReqPlayerList(), 5000).ConfigureAwait(false);
            if (list?.Players == null || list.Players.Length == 0) return false;

            PlayerId = list.Players[0].PlayerId;
            var sel = await CallAsync<ResSelectPlayer>(Msg.ReqSelectPlayer,
                new ReqSelectPlayer { PlayerId = PlayerId }, 5000).ConfigureAwait(false);
            return sel != null && sel.Code == ErrorCode.Ok;
        }

        public async Task<T> CallAsync<T>(uint msgId, IMessage req, int timeoutMs = 8000) where T : class, IMessage
        {
            uint respId = RespMap.TryGetValue(msgId, out var rid) ? rid : msgId;
            var tcs = new TaskCompletionSource<IMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters[respId] = tcs;   // 每个客户端同一消息类型串行发，单槽足够

            Send(msgId, req);

            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (done != tcs.Task) { _waiters.TryRemove(respId, out _); return null; }
            return await tcs.Task.ConfigureAwait(false) as T;
        }

        private void Send(uint msgId, IMessage msg)
        {
            try
            {
                var buf = new byte[FrameHeader.MaxFrameLength];
                int n = Codec.Encode(msgId, 0, Channel.Reliable, msg, buf);
                if (n > 0) _stream.Write(buf, 0, n);
            }
            catch { }
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buf = new byte[32 * 1024];
            int len = 0;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n = await _stream.ReadAsync(buf.AsMemory(len), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    len += n;

                    int offset = 0;
                    while (len - offset >= FrameHeader.Size)
                    {
                        var span = buf.AsSpan(offset, len - offset);
                        if (!FrameHeader.TryRead(span, out var header)) return;

                        int total = (int)header.Length;
                        if (span.Length < total) break;

                        IMessage msg;
                        try { msg = Codec.Decode(in header, span.Slice(FrameHeader.Size, total - FrameHeader.Size)); }
                        catch { offset += total; continue; }

                        if (_waiters.TryRemove(header.MsgId, out var tcs)) tcs.TrySetResult(msg);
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

        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { }
            try { _tcp?.Close(); } catch { }
        }
    }
}
