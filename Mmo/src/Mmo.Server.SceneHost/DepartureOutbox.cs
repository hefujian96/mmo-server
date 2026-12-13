using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Redis;
using Mmo.Shared.Rpc;
using StackExchange.Redis;

namespace Mmo.Server.SceneHost;

// 场景线程只投递不可变快照。Redis 存储成功前保留在有界出口中，之后可由任意场景实例恢复。
internal sealed class DepartureOutbox
{
    private sealed record Departure(long PlayerId, int Map, float X, float Z, long Epoch);
    private readonly BaseEgress _workers = new(32, 8192);
    private readonly CancellationTokenSource _stop = new();
    private static RedisKey Pending => RedisBus.Key("departures:pending");
    private static RedisKey Failed => RedisBus.Key("departures:failed");
    private Task _recovery;
    private long _retried, _confirmed, _replaced, _conflicts, _remaining;

    public string Stats => $"{_workers.Stats} recovered={_retried} confirmed={_confirmed} replaced={_replaced} conflicts={_conflicts} redisPending={_remaining}";

    public void Start() => _recovery = Task.Run(RecoverAsync);

    public bool Post(long pid, int map, float x, float z, long epoch)
    {
        var item = new Departure(pid, map, x, z, epoch);
        return _workers.Post(async () =>
        {
            string json = JsonSerializer.Serialize(item);
            int attempts = 0;
            while (true)
            {
                try
                {
                    await RedisBus.Db.SortedSetAddAsync(Pending, json, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 6000);
                    break;
                }
                catch (Exception ex)
                {
                    if (++attempts == 1 || attempts % 10 == 0)
                        Log.Error($"[departures] 未写入待办 pid={pid} epoch={epoch} {ex.Message}");
                    await Task.Delay(500, _stop.Token);
                }
            }
            await DeliverAsync(item, json);
        });
    }

    private async Task RecoverAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, _stop.Token);
                var db = RedisBus.Db;
                _remaining = await db.SortedSetLengthAsync(Pending);
                if (_remaining == 0) continue;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                // 仅延期到期的任务。进程在发出 RPC 后崩溃，其他节点仍可按原版本重试。
                var due = (RedisResult[])await db.ScriptEvaluateAsync(@"
local items=redis.call('ZRANGEBYSCORE',KEYS[1],'-inf',ARGV[1],'LIMIT',0,128)
for _,v in ipairs(items) do redis.call('ZADD',KEYS[1],ARGV[2],v) end
return items", new RedisKey[] { Pending }, new RedisValue[] { now, now + 10000 });
                foreach (string json in Array.ConvertAll(due, x => (string)x))
                {
                    if (!_workers.Post(() => DeliverAsync(JsonSerializer.Deserialize<Departure>(json), json))) break;
                    Interlocked.Increment(ref _retried);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception ex) { Log.Warn($"[departures] 恢复扫描失败 {ex.Message}"); }
        }
    }

    private async Task DeliverAsync(Departure item, string json)
    {
        var (pid, map, x, z, epoch) = item;
        var client = RpcClient.For("base");
        var saved = await client.CallAsync(RpcMethod.SavePosition,
            new RpcSavePosReq { MapId = map, X = x, Z = z, Sequence = RpcSavePosReq.Final },
            2200, opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()), sessionEpoch: epoch);
        var result = saved.Payload is { Length: > 0 } ? RpcCodec.Deserialize<RpcPositionResult>(saved.Payload) : null;
        bool matches = result?.Epoch == epoch && result.Sequence == RpcSavePosReq.Final;
        if (saved.Code == ErrorCode.AlreadyOnline || (matches && result.Status == PositionStatus.Superseded))
        {
            Interlocked.Increment(ref _replaced);
        }
        else if (matches && result.Status is PositionStatus.Conflict or PositionStatus.Missing)
        {
            await RedisBus.Db.SetAddAsync(Failed, json);
            Interlocked.Increment(ref _conflicts);
            Log.Error($"[departures] 位置待人工核对 pid={pid} epoch={epoch} status={result.Status}");
        }
        else
        {
            if (saved.Code != 0 || !matches || result.Status != PositionStatus.Committed)
                throw new InvalidOperationException($"position pending pid={pid} epoch={epoch} code={saved.Code}");
            // 可独立重放。上次已删除路由也要继续执行 Offline，后者同样校验会话代次。
            await PlayerSessions.Live.CloseRouteAsync(pid, epoch);
            var offline = await client.CallAsync(RpcMethod.Offline, new RpcOfflineReq { PlayerId = pid },
                2000, opId: RpcCodec.MakeOpId(pid, 0, Trace.Next()), sessionEpoch: epoch);
            if (offline.Code != 0 && offline.Code != ErrorCode.AlreadyOnline)
                throw new InvalidOperationException($"offline pending pid={pid} epoch={epoch} code={offline.Code}");
            Interlocked.Increment(ref _confirmed);
        }
        await RedisBus.Db.SortedSetRemoveAsync(Pending, json);
    }

    public async Task StopAsync()
    {
        _stop.CancelAfter(TimeSpan.FromSeconds(5));
        int left = await _workers.StopAsync(TimeSpan.FromSeconds(5));
        _stop.Cancel();
        if (_recovery != null) await _recovery;
        if (left > 0) Log.Error($"[departures] 未排空 {left} 条，检查待办和未写入日志");
    }
}
