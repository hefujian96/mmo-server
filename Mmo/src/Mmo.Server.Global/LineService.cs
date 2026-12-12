using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Mmo.Core.Diagnostics;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;
using Mmo.Shared.Rpc;

namespace Mmo.Server.Global;

/// <summary>
/// Line 服务：**场景分片与线路由**（方案 B：独立服务）。
///
/// <para>职责只有三件事：</para>
/// <list type="number">
/// <item>场景进程启动时注册自己托管的 <c>(mapId, lineId)</c>、地址、容量，并每 2 秒续约；</item>
/// <item>网关为进图玩家申请线路：按"最空"选一条线，返回 <c>(SceneKey, Host, Port)</c>；</item>
/// <item>场景进程上报各线路当前人数，供分配时做负载均衡。</item>
/// </list>
///
/// <para>
/// 为什么不让网关按"最低负载"直接连 scene：那样不同网关可能连到不同场景进程，
/// 同一个玩家的移动/施法会打到没有他实体的场景。分配必须是**粘性**的，
/// 由 Line 服务统一裁决，网关把结果记在会话上。
/// </para>
///
/// <para>状态全内存：Line 服务重启后，场景进程会在下一次续约（≤2s）重新注册，网关新进图不受影响。</para>
/// </summary>
public sealed class LineService : IDisposable
{
    /// <summary>超过这个时间没续约的线路视为下线（场景进程重启/崩溃）。</summary>
    private const long TtlMs = 8_000;

    private sealed class LineEntry
    {
        public long SceneKey;
        public int MapId;
        public int LineId;
        public string Host = "";
        public int Port;
        public int Capacity = 1;
        public int Players;
        public LineReservations Seats;
        public long LastSeenMs;
    }

    private readonly ConcurrentDictionary<long, LineEntry> _lines = new();
    private readonly RpcServer _rpc;

    private long _registerCalls;
    private long _assignCalls;
    private long _assignFail;
    private long _reportCalls;

    public LineService(int port)
    {
        _rpc = new RpcServer("line", port);
        Register();
    }

    public void Start() => _rpc.Start();

    public void Dispose() => _rpc.Dispose();

    private void Register()
    {
        _rpc.Register(RpcMethod.LineRegister, env =>
        {
            var req = RpcCodec.Deserialize<RpcLineRegisterReq>(env.Payload);
            if (req.SceneKey == 0 || req.Port <= 0 || string.IsNullOrEmpty(req.Host))
                return new RpcEnvelope { Code = ErrorCode.InvalidParam };

            var seats = _lines.TryGetValue(req.SceneKey, out var existing) &&
                existing.Host == req.Host && existing.Port == req.Port ? existing.Seats : new LineReservations();
            seats.Report(Environment.TickCount64);
            _lines[req.SceneKey] = new LineEntry
            {
                Seats = seats,
                SceneKey = req.SceneKey,
                MapId = req.MapId,
                LineId = req.LineId,
                Host = req.Host,
                Port = req.Port,
                Capacity = Math.Max(1, req.Capacity),
                Players = Math.Max(0, req.Players),
                LastSeenMs = Environment.TickCount64,
            };

            long n = Interlocked.Increment(ref _registerCalls);
            if (n % 50 == 1) Log.Info($"[line] 已注册 {_lines.Count} 条线路 {DescribeSnapshot()}");

            return Ok(new RpcAck());
        });

        _rpc.Register(RpcMethod.LineReport, env =>
        {
            var req = RpcCodec.Deserialize<RpcLineReportReq>(env.Payload);
            if (_lines.TryGetValue(req.SceneKey, out var e))
            {
                e.Players = Math.Max(0, req.Players);
                e.LastSeenMs = Environment.TickCount64;
                e.Seats.Report(e.LastSeenMs);
            }

            Interlocked.Increment(ref _reportCalls);
            return Ok(new RpcAck());
        });

        _rpc.Register(RpcMethod.LineAssign, env =>
        {
            var req = RpcCodec.Deserialize<RpcLineAssignReq>(env.Payload);
            Interlocked.Increment(ref _assignCalls);

            long now = Environment.TickCount64;

            // 只考虑：同地图、未过期、还有容量
            LineEntry best = null;
            double bestScore = double.MaxValue;

            foreach (var e in _lines.Values)
            {
                if (req.MapId > 0 && e.MapId != req.MapId) continue;
                if (now - e.LastSeenMs > TtlMs) continue;
                int load = e.Players + e.Seats.Pending(now);
                if (e.Seats.Contains(req.PlayerId, env.SessionEpoch))
                {
                    best = e;
                    break;
                }
                if (load >= e.Capacity) continue;

                // 负载率越低越好；同分时按 lineId 稳定排序，避免抖动
                double score = (double)load / e.Capacity;
                if (score < bestScore || (Math.Abs(score - bestScore) < 1e-9 && best != null && e.LineId < best.LineId))
                {
                    best = e;
                    bestScore = score;
                }
            }

            if (best == null)
            {
                Interlocked.Increment(ref _assignFail);
                Log.Warn($"[line] 无可用线路 map={req.MapId} pid={req.PlayerId}（已注册 {_lines.Count} 条）");
                return Ok(new RpcLineAssignResp { Code = ErrorCode.NotFound });
            }

            best.Seats.Reserve(req.PlayerId, env.SessionEpoch, now);
            return Ok(new RpcLineAssignResp
            {
                Code = ErrorCode.Ok,
                SceneKey = best.SceneKey,
                Host = best.Host,
                Port = best.Port,
                LineId = best.LineId,
            });
        });

        _rpc.Register(RpcMethod.LineRelease, env =>
        {
            var req = RpcCodec.Deserialize<RpcLineReleaseReq>(env.Payload);
            if (_lines.TryGetValue(env.SceneKey, out var e))
                e.Seats.Complete(req.PlayerId, env.SessionEpoch, req.Entered);
            return Ok(new RpcAck());
        });

        // 场景停服：立即摘除本进程的线路，别让网关在 TTL 窗口里继续分配过来。
        _rpc.Register(RpcMethod.LineUnregister, env =>
        {
            var req = RpcCodec.Deserialize<RpcLineUnregisterReq>(env.Payload);
            int removed = 0;

            foreach (var kv in _lines)
            {
                if (req.SceneKey != 0 && kv.Key != req.SceneKey) continue;
                if (!string.IsNullOrEmpty(req.Host) && (kv.Value.Host != req.Host || kv.Value.Port != req.Port)) continue;
                if (_lines.TryRemove(kv.Key, out _)) removed++;
            }

            Log.Info($"[line] 摘除线路 {removed} 条 host={req.Host} port={req.Port} key=0x{req.SceneKey:X}");
            return Ok(new RpcAck());
        });
    }

    private string DescribeSnapshot()
    {
        long now = Environment.TickCount64;
        var alive = _lines.Values.Where(e => now - e.LastSeenMs <= TtlMs)
                                 .OrderBy(e => e.MapId).ThenBy(e => e.LineId)
                                 .Select(e => $"{e.MapId}:{e.LineId}@{e.Host}:{e.Port}({e.Players}/{e.Capacity})");
        return string.Join(" ", alive);
    }

    public string Stats =>
        $"lines={_lines.Count} register={Interlocked.Read(ref _registerCalls)} " +
        $"assign={Interlocked.Read(ref _assignCalls)} fail={Interlocked.Read(ref _assignFail)} " +
        $"report={Interlocked.Read(ref _reportCalls)}";

    private static RpcEnvelope Ok(IMessage msg) => new() { Code = 0, Payload = RpcCodec.Serialize(msg) };
}
