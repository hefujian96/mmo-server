using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Mmo.Shared.Redis;

/// <summary>
/// Redis 连接单例。
/// <para>
/// **启动自检**：各进程启动时调用 <see cref="RequireAvailable"/>，Redis 不可用直接终止进程。
/// </para>
/// <para>
/// **运行期降级**：连接断开后 <see cref="IsAvailable"/> 变 false，业务退回本地实现
/// （静态服务表 / 内存锁 / 内存排行）——这是运行期容错，不是启动兜底。
/// </para>
/// </summary>
public static class RedisBus
{
    public const string DefaultConnection = "127.0.0.1:6379,abortConnect=false,connectTimeout=2000,syncTimeout=2000";

    /// <summary>统一 key 前缀，避免和同机其它项目撞车。</summary>
    public const string Prefix = "mmo:";

    private static ConnectionMultiplexer _conn;
    private static IDatabase _db;
    private static volatile bool _available;
    private static readonly object _lock = new();

    public static bool IsAvailable => _available;
    public static IDatabase Db => _db;
    public static ConnectionMultiplexer Conn => _conn;

    public static string Key(string k) => Prefix + k;

    /// <summary>初始化。连接失败不抛异常，只标记不可用。</summary>
    public static bool Init(string connectionString = null)
    {
        if (_conn != null) return _available;

        lock (_lock)
        {
            if (_conn != null) return _available;

            var cs = connectionString
                     ?? Environment.GetEnvironmentVariable("MMO_REDIS")
                     ?? DefaultConnection;

            try
            {
                var cfg = ConfigurationOptions.Parse(cs);
                cfg.AbortOnConnectFail = false;
                cfg.ConnectTimeout = 2000;
                cfg.SyncTimeout = 2000;
                cfg.ConnectRetry = 1;

                _conn = ConnectionMultiplexer.Connect(cfg);
                _db = _conn.GetDatabase();

                // 探活
                _db.Ping();

                _available = true;
                Console.WriteLine($"[redis] 已连接 {cs}");

                _conn.ConnectionFailed += (_, e) =>
                {
                    _available = false;
                    Console.WriteLine($"[redis] 连接断开：{e.Exception?.Message}");
                };
                _conn.ConnectionRestored += (_, _) =>
                {
                    _available = true;
                    Console.WriteLine("[redis] 连接恢复");
                };
            }
            catch (Exception ex)
            {
                _available = false;
                Console.WriteLine($"[redis] 连接失败：{ex.Message}");
            }

            return _available;
        }
    }

    /// <summary>
    /// 启动自检：Redis 必须可用，否则打印原因并以退出码 1 终止进程。
    /// <para>服务发现 / 分布式锁 / 排行都依赖 Redis，本项目不做文件或内存持久化兜底。</para>
    /// </summary>
    public static void RequireAvailable(string role)
    {
        if (Init()) return;

        string cs = Environment.GetEnvironmentVariable("MMO_REDIS") ?? DefaultConnection;
        Console.Error.WriteLine($"[redis] 不可用（{cs}）——{role} 拒绝启动：本项目要求 Redis 必须可用");
        Environment.Exit(1);
    }

    public static void Shutdown()
    {
        try { _conn?.Close(); } catch { }
        _conn = null;
        _db = null;
        _available = false;
    }
}

/// <summary>
/// 分布式锁。
/// <para>
/// <c>SET key token NX PX ttl</c> 加锁；释放用 Lua 比对 token 再删，
/// 避免"锁超时后被别人拿到，自己却把别人的锁删了"。
/// 单实例 Redis 足够；不用 Redlock（多节点时钟漂移有争议）。
/// </para>
/// </summary>
public static class RedisLock
{
    private const string ReleaseScript = @"
if redis.call('get', KEYS[1]) == ARGV[1] then
  return redis.call('del', KEYS[1])
else
  return 0
end";

    /// <summary>加锁成功返回 token；失败返回 null。Redis 不可用时返回空串（表示放行）。</summary>
    public static string Acquire(string key, TimeSpan ttl)
    {
        if (!RedisBus.IsAvailable) return "";   // 降级：直接放行

        try
        {
            var token = Guid.NewGuid().ToString("N");
            bool ok = RedisBus.Db.StringSet(RedisBus.Key("lock:" + key), token, ttl, When.NotExists);
            return ok ? token : null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[lock] acquire {key} 失败，降级放行：{ex.Message}");
            return "";
        }
    }

    public static void Release(string key, string token)
    {
        if (!RedisBus.IsAvailable || string.IsNullOrEmpty(token)) return;

        try
        {
            RedisBus.Db.ScriptEvaluate(ReleaseScript,
                new RedisKey[] { RedisBus.Key("lock:" + key) },
                new RedisValue[] { token });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[lock] release {key} 失败：{ex.Message}");
        }
    }

    /// <summary>包一层 using 风格的锁。</summary>
    public static bool Run(string key, TimeSpan ttl, Action action)
    {
        var token = Acquire(key, ttl);
        if (token == null) return false;

        try { action(); return true; }
        finally { Release(key, token); }
    }
}

/// <summary>
/// 基于 Redis 的服务发现。
/// <para>
/// <c>mmo:svc:{service}</c> 是一个 Hash：field = 实例 id，value = <c>host|port|load|expiresAt</c>。
/// 每个实例独立记录 15 秒有效期。Hash 的 TTL 只负责最后一个实例退出后的清理。
/// </para>
/// <para>
/// Redis 不可用时退回静态 <c>services.json</c>（见 ServiceCatalog）。
/// </para>
/// </summary>
public sealed class RedisServiceRegistry : IDisposable
{
    private const int TtlSeconds = 15;
    private const int HeartbeatMs = 5000;

    private readonly string _service;
    private readonly string _instanceId;
    private readonly string _host;
    private readonly int _port;

    private Timer _timer;
    private volatile int _load;

    public RedisServiceRegistry(string service, string host, int port)
    {
        _service = service;
        _host = host;
        _port = port;
        _instanceId = $"{service}@{host}:{port}";
    }

    private static RedisKey HashKey(string service) => RedisBus.Key("svc:" + service);

    /// <summary>上报负载（连接数等），心跳会把它写进去。</summary>
    public void ReportLoad(int load) => _load = load;

    public void Start()
    {
        if (!RedisBus.IsAvailable)
        {
            Console.WriteLine($"[discovery] Redis 不可用，{_service} 仅使用静态配置");
            return;
        }

        Publish();

        _timer = new Timer(_ => Publish(), null, HeartbeatMs, HeartbeatMs);
        Console.WriteLine($"[discovery] {_service} 已注册到 Redis（TTL {TtlSeconds}s）");
    }

    private void Publish()
    {
        if (!RedisBus.IsAvailable) return;

        try
        {
            var key = HashKey(_service);
            long expiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + TtlSeconds;
            RedisBus.Db.HashSet(key, _instanceId, $"{_host}|{_port}|{_load}|{expiresAt}");
            RedisBus.Db.KeyExpire(key, TimeSpan.FromSeconds(TtlSeconds));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[discovery] 心跳失败：{ex.Message}");
        }
    }

    /// <summary>只接受带实例过期时间的心跳，避免同服务的健康节点替故障节点续期。</summary>
    public static bool TryParseHeartbeat(string value, long now, out string host, out int port, out int load)
    {
        host = null;
        port = load = 0;
        var fields = value?.Split('|');
        if (fields == null || fields.Length != 4 || string.IsNullOrWhiteSpace(fields[0])
            || !int.TryParse(fields[1], out port) || port is < 1 or > 65535
            || !int.TryParse(fields[2], out load) || load < 0
            || !long.TryParse(fields[3], out long expiresAt) || expiresAt <= now) return false;
        host = fields[0];
        return true;
    }

    /// <summary>
    /// 解析某个服务的所有实例，返回负载最低的一个。
    /// Redis 不可用或没有实例时返回 false（调用方退回静态配置）。
    /// </summary>
    public static bool TryResolve(string service, out string host, out int port)
    {
        host = null;
        port = 0;

        if (!RedisBus.IsAvailable) return false;

        try
        {
            var entries = RedisBus.Db.HashGetAll(HashKey(service));
            if (entries == null || entries.Length == 0) return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int bestLoad = int.MaxValue;
            int ties = 0;

            // 负载相同怎么办？以前取"第一个"，结果所有登录都压到同一台网关
            // （开双网关时 gw-b 一条进图都没有）。这里用蓄水池抽样：
            // 在"同样最闲"的实例里均匀随机挑一个，天然把连接摊开。
            foreach (var e in entries)
            {
                if (!TryParseHeartbeat(e.Value.ToString(), now, out var candidate, out var candidatePort, out int load))
                    continue;
                if (load > bestLoad) continue;
                if (load < bestLoad)
                {
                    bestLoad = load;
                    ties = 0;
                }
                if (Random.Shared.Next(++ties) != 0) continue;
                host = candidate;
                port = candidatePort;
            }

            return host != null && port > 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[discovery] resolve {service} 失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>取某服务的所有实例（运维/诊断用）。</summary>
    public static Dictionary<string, string> ListInstances(string service)
    {
        var result = new Dictionary<string, string>();
        if (!RedisBus.IsAvailable) return result;

        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var e in RedisBus.Db.HashGetAll(HashKey(service)))
                if (TryParseHeartbeat(e.Value.ToString(), now, out _, out _, out _))
                    result[e.Name.ToString()] = e.Value.ToString();
        }
        catch { }

        return result;
    }

    public void Dispose()
    {
        _timer?.Dispose();

        if (!RedisBus.IsAvailable) return;
        try { RedisBus.Db.HashDelete(HashKey(_service), _instanceId); } catch { }
    }
}
/// <summary>
/// 排行榜写入器。
/// <para>
/// **由 Base 进程调用**——它拥有玩家数据（名字/等级/金币），
/// 写完 ZSET 后 Center 的 RankTop 直接读 Redis，多实例天然一致。
/// Redis 不可用时静默跳过，Center 会退回内存排序。
/// </para>
/// </summary>
public static class RankWriter
{
    // 仅隔离测试显式关闭时生效。调用方也跳过专为排名进行的缓存加载。
    public static bool Enabled { get; } = Environment.GetEnvironmentVariable("MMO_TEST_SKIP_RANK") != "1";
    private static long _lastWriteMs;

    /// <summary>
    /// 跨服榜：同一个 Redis 里用 <c>cross:rank:*</c> 聚合多个区。
    /// member 用 <c>serverId:pid</c>，避免不同区的 pid 撞车；名字放 hash 里。
    /// </summary>
    public static void PublishCross(long pid, string name, int level, long coin)
    {
        if (!Enabled || !RedisBus.IsAvailable || pid <= 0) return;

        try
        {
            string serverId = Environment.GetEnvironmentVariable("MMO_SERVER_ID");
            if (string.IsNullOrEmpty(serverId)) serverId = "s1";

            string member = serverId + ":" + pid;

            RedisBus.Db.SortedSetAdd(RedisBus.Key("cross:rank:level"), member, level);
            RedisBus.Db.SortedSetAdd(RedisBus.Key("cross:rank:coin"), member, coin);

            if (!string.IsNullOrEmpty(name))
                RedisBus.Db.HashSet(RedisBus.Key("cross:rank:name"), member, name);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[rank] cross publish 失败：{ex.Message}");
        }
    }

    public static void Publish(long pid, string name, int level, long coin)
    {
        if (!Enabled || !RedisBus.IsAvailable || pid <= 0) return;

        try
        {
            RedisBus.Db.SortedSetAdd(RedisBus.Key("rank:level"), pid, level);
            RedisBus.Db.SortedSetAdd(RedisBus.Key("rank:coin"), pid, coin);
            if (!string.IsNullOrEmpty(name))
                RedisBus.Db.HashSet(RedisBus.Key("rank:name"), pid, name);

            _lastWriteMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // 跨服榜（同一 Redis 聚合多区）
            PublishCross(pid, name, level, coin);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[rank] publish 失败：{ex.Message}");
        }
    }
}
