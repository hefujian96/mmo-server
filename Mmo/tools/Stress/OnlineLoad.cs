using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Tools.Stress;

internal static partial class Program
{
    private static bool _onlineRun;
    private static long _moves, _attacks, _pickupSent, _picked, _pickupRejected, _chatRejected;
    private static readonly ConcurrentDictionary<int, long> Offers = new();
    private static volatile ConcurrentQueue<Reply> _window;
    private readonly record struct Reply(string Name, int Code, double Ms);

    private static double? P99(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? null : Math.Round(sorted[(int)Math.Ceiling(sorted.Length * .99) - 1], 2);
    }

    private static async Task<int> RunOnlineAsync(string[] args)
    {
        if (args.Length != 4 || Environment.GetEnvironmentVariable("MMO_SELFTEST_REDIS") != "127.0.0.1:14878")
            throw new ArgumentException("Use test-isolated.ps1 -OnlineSteps to run the local stack");
        var steps = args[1].Split(',').Select(int.Parse).ToArray();
        int ramp = int.Parse(args[2]), seconds = int.Parse(args[3]);
        if (steps.Length == 0 || steps.Length > 12 || !steps.SequenceEqual(steps.Distinct().Order()) ||
            steps[0] <= 0 || steps[^1] > 10000 || ramp is < 1 or > 200 || seconds is < 15 or > 600)
            throw new ArgumentException("Invalid steps, ramp or hold time");

        _onlineRun = true;
        using var stop = new CancellationTokenSource();
        var clients = new List<StressClient>();
        int Live() => clients.Count(c => c.Online);
        bool complete = true;
        try
        {
            foreach (int target in steps)
            {
                int previous = clients.Count;
                Console.WriteLine($"RAMP target={target} start={DateTimeOffset.Now:O} rate={ramp}");
                var clock = Stopwatch.StartNew();
                while (clients.Count < target)
                {
                    int end = Math.Min(target, clients.Count + Math.Max(1, ramp / 5));
                    while (clients.Count < end)
                        clients.Add(new StressClient(clients.Count, 8080, "online", null, 0, stop.Token));
                    int delay = (int)((clients.Count - previous) * 1000L / ramp - clock.ElapsedMilliseconds);
                    if (delay > 0) await Task.Delay(delay);
                }
                var deadline = clock.Elapsed.TotalSeconds + 20;
                while (Interlocked.Read(ref _entered) < target && clock.Elapsed.TotalSeconds < deadline)
                    await Task.Delay(200);
                await Task.Delay(3000);
                var cohort = clients.Skip(previous).ToArray();
                var replies = new ConcurrentQueue<Reply>();
                int initial = Live(), min = initial;
                long sent = _sendFrames, recv = _recvFrames, moves = _moves, attacks = _attacks, damage = _damageDealt;
                long chat = _chatSent, chatAck = _chatAcks, chatFail = _chatRejected;
                long pickups = _pickupSent, picked = _picked, rejected = _pickupRejected;
                var start = DateTimeOffset.Now;
                _window = replies;
                clock.Restart();
                Console.WriteLine($"HOLD target={target} live={initial} start={start:O}");
                while (clock.Elapsed.TotalSeconds < seconds)
                {
                    await Task.Delay(1000);
                    min = Math.Min(min, Live());
                }
                _window = null;
                double elapsed = clock.Elapsed.TotalSeconds;
                var finish = DateTimeOffset.Now;
                var live = clients.Where(c => c.Online).ToArray();
                var results = replies.ToArray();
                var report = new
                {
                    target, start, finish, elapsed, initial, min, live = live.Length, entered = _entered,
                    lost = _lost, connFail = _connFail, loginFail = _loginFail, errors = _errors,
                    orderErrors = _enterOrderViolations,
                    scenes = live.GroupBy(c => c.SceneId).ToDictionary(g => g.Key, g => g.Count()),
                    loginP99 = P99(cohort.Where(c => c.Entered).Select(c => (double)c.LoginMs)),
                    enterP99 = P99(cohort.Where(c => c.Entered).Select(c => (double)c.EnterMs)),
                    sent = _sendFrames - sent, received = _recvFrames - recv, moves = _moves - moves,
                    attacks = _attacks - attacks, damage = _damageDealt - damage,
                    chat = _chatSent - chat, chatAck = _chatAcks - chatAck, chatRejected = _chatRejected - chatFail,
                    pickups = _pickupSent - pickups, picked = _picked - picked, pickupRejected = _pickupRejected - rejected,
                    requests = results.Length, success = results.Count(x => x.Code == 0),
                    timeouts = results.Count(x => x.Code == -1), p99Ms = P99(results.Where(r => r.Code == 0).Select(r => r.Ms)),
                    operations = results.GroupBy(r => r.Name).ToDictionary(g => g.Key, g => new
                    {
                        counts = g.GroupBy(r => r.Code).ToDictionary(h => h.Key, h => h.Count()),
                        p99Ms = P99(g.Where(r => r.Code == 0).Select(r => r.Ms))
                    })
                };
                Console.WriteLine("ONLINE " + JsonSerializer.Serialize(report));
                complete &= min == target && live.Length == target && _errors == 0 && _lost == 0 &&
                    _loginFail == 0 && _connFail == 0 && report.success > 0 && report.timeouts == 0;
                if (min < target * .95 || report.success == 0 || report.timeouts > report.requests * .05) break;
            }
        }
        finally
        {
            stop.Cancel();
            foreach (var client in clients) client.Dispose();
        }
        Console.WriteLine($"ONLINE_END highestAttempt={clients.Count} complete={complete}");
        return complete && clients.Count == steps[^1] ? 0 : 1;
    }

    private sealed partial class StressClient
    {
        private long _playerId, _loginMs, _enterMs;
        private int _sceneId;
        private volatile uint _expected;
        private TaskCompletionSource<IMessage> _response;
        public int SceneId => _sceneId;
        public bool Entered => _sceneId > 0;
        public bool Online => Entered && Volatile.Read(ref _disposed) == 0;
        public long LoginMs => _loginMs;
        public long EnterMs => _enterMs;

        private void TryPickup(EntityView drop)
        {
            if (drop.OwnerPlayerId != _playerId) return;
            float dx = drop.X - _x, dz = drop.Z - _z;
            if (dx * dx + dz * dz > 16) return;
            Interlocked.Increment(ref _pickupSent);
            _ = SendAsync(Msg.ReqPickup, new ReqPickup { DropWorldId = drop.WorldId });
        }

        // One business request at a time per connection. Stop after a timeout so a late response
        // cannot be mistaken for a newer request with the same message id.
        private async Task<IMessage> Query(string name, uint requestId, IMessage request, uint responseId)
        {
            var result = new TaskCompletionSource<IMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _response = result;
            _expected = responseId;
            long begin = Stopwatch.GetTimestamp();
            try
            {
                await SendAsync(requestId, request);
                var reply = await result.Task.WaitAsync(TimeSpan.FromSeconds(5), _cts.Token);
                int code = reply switch
                {
                    ResShop r => r.Code, ResMail r => r.Code, ResArena r => r.Code, ResRank r => r.Code,
                    ResActivityList r => r.Code, ResDungeonList r => r.Code, ResHome r => r.Code,
                    ResLife r => r.Code, ResAuction r => r.Code, ResSignIn r => r.Code,
                    ResShopBuy r => r.Code, ResBackpack => 0, _ => -2
                };
                _window?.Enqueue(new Reply(name, code, Stopwatch.GetElapsedTime(begin).TotalMilliseconds));
                return code == 0 ? reply : null;
            }
            catch (TimeoutException)
            {
                _window?.Enqueue(new Reply(name, -1, Stopwatch.GetElapsedTime(begin).TotalMilliseconds));
                throw;
            }
            finally { _expected = 0; _response = null; }
        }

        private async Task BusinessLoopAsync()
        {
            var ct = _cts.Token;
            try
            {
                await Task.Delay((_index * 7919) % 5000, ct);
                int role = _index % 20, pair = _index / 20;
                bool funded = role < 2 && await Query("sign", Msg.ReqSignIn, new ReqSignIn(), Msg.ResSignIn) != null;
                for (int cycle = 0; !ct.IsCancellationRequested; cycle++)
                {
                    switch ((cycle + _index) % 9)
                    {
                        case 0: await Query("shop", Msg.ReqShopList, new ReqShopList(), Msg.ResShopList); break;
                        case 1: await Query("mail", Msg.ReqMailList, new ReqMailList(), Msg.ResMailList); break;
                        case 2: await Query("arena", Msg.ReqArenaInfo, new ReqArenaInfo(), Msg.ResArenaInfo); break;
                        case 3:
                            if (Mmo.Shared.Redis.RankWriter.Enabled)
                                await Query("rank", Msg.ReqRankTop, new ReqRankTop { Type = 1, Count = 10 }, Msg.ResRankTop);
                            break;
                        case 4: await Query("activities", Msg.ReqActivityList, new ReqActivityList(), Msg.ResActivityList); break;
                        case 5: await Query("dungeons", Msg.ReqDungeonList, new ReqDungeonList(), Msg.ResDungeonList); break;
                        case 6: await Query("home", Msg.ReqHomeInfo, new ReqHomeInfo(), Msg.ResHomeInfo); break;
                        case 7: await Query("life", Msg.ReqLifeInfo, new ReqLifeInfo(), Msg.ResLifeInfo); break;
                        case 8: await Query("lots", Msg.ReqAuctionList, new ReqAuctionList { Page = 1, PageSize = 10 }, Msg.ResAuctionList); break;
                    }
                    if (funded && role == 0 && cycle % 6 == 0 && !Offers.ContainsKey(pair))
                    {
                        var buy = new ReqShopBuy { Tid = 5009, Num = 1, OrderId = $"shop-{cycle}" };
                        if (await Query("purchase", Msg.ReqShopBuy, buy, Msg.ResShopBuy) != null)
                        {
                            var bag = await Query("bag", Msg.ReqPullBackpack, new ReqPullBackpack(), Msg.ResBackpack) as ResBackpack;
                            var item = bag?.Items?.FirstOrDefault(it => it.Tid == 5009);
                            if (item != null)
                            {
                                var sell = new ReqAuctionSell { InstanceId = item.InstanceId, Tid = 5009, Num = item.Num,
                                    Price = 5, Mode = 0, OrderId = $"sell-{cycle}" };
                                if (await Query("list", Msg.ReqAuctionSell, sell, Msg.ResAuctionSell) is ResAuction sale)
                                    Offers[pair] = sale.AuctionId;
                            }
                        }
                    }
                    if (funded && role == 1 && Offers.TryRemove(pair, out long auction))
                        await Query("buy", Msg.ReqAuctionBuy, new ReqAuctionBuy { AuctionId = auction,
                            OrderId = $"buy-{auction}" }, Msg.ResAuctionBuy);
                    await Task.Delay(5000, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e)
            {
                Interlocked.Increment(ref _errors);
                Console.Error.WriteLine($"[business] index={_index} {e.GetType().Name}");
            }
        }
    }
}
