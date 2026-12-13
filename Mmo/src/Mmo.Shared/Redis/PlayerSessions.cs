using System;
using System.Text.Json;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Mmo.Shared.Redis;

/// <summary>跨网关接管时沿用原场景，玩家离场后才能重新分线。</summary>
public sealed record SceneAddress(string Host, int Port, long SceneKey, int LineId, int MapId);

/// <summary>选角时分配版本，注册和续租仅在低频控制路径访问 Redis。</summary>
public sealed class PlayerSessions
{
    public const int LeaseSeconds = 180;
    private readonly IDatabase _db;
    private readonly string _prefix;
    private RedisKey Owner(long pid) => _prefix + "owner:" + pid;
    private RedisKey Sequence => _prefix + "epoch";
    private RedisChannel Replaced => RedisChannel.Literal(_prefix + "replaced");

    public static PlayerSessions Live => new(RedisBus.Db, RedisBus.Key("session:"));

    public PlayerSessions(IDatabase db, string prefix)
    {
        _db = db ?? throw new InvalidOperationException("Session store unavailable");
        _prefix = prefix;
    }

    // 按十进制字符串比较，不经 Lua double。保留 Redis 自增序列及现有玩家版本的上界。
    // 时间下界降低 Redis 丢失所有键后重用旧版本的风险。时钟回拨和同时丢失全部持久数据仍需运维隔离。
    private const string Claim = @"
local old = redis.call('HGET', KEYS[1], 'epoch')
local current = redis.call('GET', KEYS[2])
local function greater(a, b)
    return a and (not b or #a > #b or (#a == #b and a > b))
end
local floor = ARGV[4]
if greater(old, floor) then floor = old end
if greater(floor, current) then redis.call('SET', KEYS[2], floor) end
redis.call('INCR', KEYS[2])
local epoch = redis.call('GET', KEYS[2])
redis.call('HSET', KEYS[1], 'epoch', epoch)
redis.call('EXPIRE', KEYS[1], ARGV[1])
if old then redis.call('PUBLISH', ARGV[2], ARGV[3] .. ':' .. old) end
return epoch";

    public async Task<long> ClaimAsync(long pid)
    {
        if (pid <= 0) throw new ArgumentOutOfRangeException(nameof(pid));
        return (long)await _db.ScriptEvaluateAsync(Claim, new[] { Owner(pid), Sequence },
            new RedisValue[] { LeaseSeconds, Replaced.ToString(), pid, DateTime.UtcNow.Ticks }).ConfigureAwait(false);
    }

    public async Task<long> CurrentEpochAsync(long pid)
        => (long?)await _db.HashGetAsync(Owner(pid), "epoch").ConfigureAwait(false) ?? 0;

    public async Task<bool> IsCurrentAsync(long pid, long epoch)
        => epoch > 0 && await _db.HashGetAsync(Owner(pid), "epoch").ConfigureAwait(false) == epoch;

    private const string Guard = @"
if redis.call('HGET', KEYS[1], 'epoch') ~= ARGV[1] then return 0 end
";

    public async Task<bool> RefreshAsync(long pid, long epoch)
        => epoch > 0 && (long)await _db.ScriptEvaluateAsync(Guard + "return redis.call('EXPIRE', KEYS[1], ARGV[2])",
            new[] { Owner(pid) }, new RedisValue[] { epoch, LeaseSeconds }).ConfigureAwait(false) == 1;

    /// <summary>先读原线。若需分配，写入时再次验证版本，多个候选只允许第一条生效。</summary>
    public async Task<SceneAddress> RouteAsync(long pid, long epoch, SceneAddress candidate = null)
    {
        if (epoch <= 0) throw new InvalidOperationException("Missing session epoch");
        var result = await _db.ScriptEvaluateAsync(Guard + @"
if redis.call('HGET',KEYS[1],'closed') == ARGV[1] then return 0 end
if ARGV[2] ~= '' then redis.call('HSETNX', KEYS[1], 'route', ARGV[2]) end
return redis.call('HGET', KEYS[1], 'route') or ''", new[] { Owner(pid) },
            new RedisValue[] { epoch, candidate == null ? "" : JsonSerializer.Serialize(candidate) }).ConfigureAwait(false);
        string json = (string)result;
        if (json == "0") throw new InvalidOperationException("Session replaced");
        return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<SceneAddress>(json);
    }

    // 最终位置使用会话末序号，提交后必须重新选角才可再次进图。
    // 申请线路失败时仍使用 ReleaseRouteAsync，允许在当前会话重新选线。
    public async Task CloseRouteAsync(long pid, long epoch)
    {
        if (epoch <= 0) throw new ArgumentOutOfRangeException(nameof(epoch));
        await _db.ScriptEvaluateAsync(Guard + @"
redis.call('HSET',KEYS[1],'closed',ARGV[1])
return redis.call('HDEL',KEYS[1],'route')", new[] { Owner(pid) }, new RedisValue[] { epoch });
    }

    public async Task<bool> ReleaseRouteAsync(long pid, long epoch)
        => epoch > 0 && (long)await _db.ScriptEvaluateAsync(Guard + "return redis.call('HDEL', KEYS[1], 'route')",
            new[] { Owner(pid) }, new RedisValue[] { epoch }).ConfigureAwait(false) == 1;

    public async Task<ChannelMessageQueue> WatchAsync(Action<long, long> revoke)
    {
        var queue = await _db.Multiplexer.GetSubscriber().SubscribeAsync(Replaced).ConfigureAwait(false);
        queue.OnMessage(message =>
        {
            string value = message.Message.ToString();
            int split = value.IndexOf(':');
            if (split > 0 && long.TryParse(value.AsSpan(0, split), out long pid) &&
                long.TryParse(value.AsSpan(split + 1), out long epoch)) revoke(pid, epoch);
        });
        return queue;
    }
}
