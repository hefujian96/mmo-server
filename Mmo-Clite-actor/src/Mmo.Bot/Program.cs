using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mmo.Game.World;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.Bot;

/// <summary>
/// 无头客户端。
/// <para>
/// 用法：<c>Mmo.Bot [httpPort] [name] [intervalMs] [seconds] [radius] [mode]</c>
/// mode: <c>wander</c>（默认，随机走动）| <c>combat</c>（自动打怪拾取）
/// </para>
/// </summary>
internal static class Program
{
    private static readonly MessageRegistry Registry = MessageRegistry.CreateDefault();
    private static readonly ProtobufNetCodec Codec = new(Registry);
    private static readonly Counters Stats = new();

    private static TaskCompletionSource<ResPlayerList> _listTcs;

    /// <summary>视野内的实体（由收到包更新，主循环读）。</summary>
    private static readonly ConcurrentDictionary<long, EntitySnapshot> World = new();

    /// <summary>无头插值验证：每个实体一个插值器（仅 MMO_BOT_INTERP=1 时启用）。</summary>
    private static readonly ConcurrentDictionary<long, SnapshotInterpolator> Interp = new();
    private static readonly ConcurrentDictionary<long, long> InterpReset = new();
    private static bool _interpEnabled;

    private static long _selfWorldId;
    private static float _selfX, _selfZ;
    private static int _selfHp, _selfMaxHp, _selfMp, _selfMaxMp;

    private sealed class EntitySnapshot
    {
        public long WorldId;
        public byte Kind;
        public float X, Z;
        public int Hp, MaxHp;
        public int Tid, Num;
        public string Name;
    }

    private sealed class Counters
    {
        public long RecvTotal;
        public long MoveTo;
        public long EntityStates;
        public long EntityEnter;
        public long EntityLeave;
        public long SyncStatus;
        public long EnterAoi;
        public long Heartbeat;
        public long Errors;

        // 战斗
        public long CastOk;
        public long CastFail;
        public long DamageDealt;
        public long DamageTaken;
        public long Kills;
        public long Pickups;
        public long ExpGain;
        public long LevelUps;
        public long MonsterState;
    }

    private static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        int httpPort = args.Length > 0 ? int.Parse(args[0]) : 8080;
        string name = args.Length > 1 ? args[1] : "bot";
        int intervalMs = args.Length > 2 ? int.Parse(args[2]) : 500;
        int seconds = args.Length > 3 ? int.Parse(args[3]) : 20;
        int radius = args.Length > 4 ? int.Parse(args[4]) : 120;
        string mode = args.Length > 5 ? args[5] : "wander";
        _interpEnabled = Environment.GetEnvironmentVariable("MMO_BOT_INTERP") == "1";

        Console.WriteLine($"[bot] 模式={mode} 登录 http://127.0.0.1:{httpPort} name={name} interp={_interpEnabled}");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        // ---------- 1) HTTP 登录 ----------
        var loginResp = await http.PostAsync(
            $"http://127.0.0.1:{httpPort}/login",
            new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json"))
            .ConfigureAwait(false);

        using var loginDoc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync().ConfigureAwait(false));
        long accountId = loginDoc.RootElement.GetProperty("accountId").GetInt64();
        string token = loginDoc.RootElement.GetProperty("token").GetString();
        Console.WriteLine($"[bot] 登录成功 accountId={accountId}");

        // ---------- 2) 取网关地址 ----------
        var enterResp = await http.PostAsync(
            $"http://127.0.0.1:{httpPort}/enter",
            new StringContent(JsonSerializer.Serialize(new { token }), Encoding.UTF8, "application/json"))
            .ConfigureAwait(false);
        using var enterDoc = JsonDocument.Parse(await enterResp.Content.ReadAsStringAsync().ConfigureAwait(false));
        string host = enterDoc.RootElement.GetProperty("host").GetString();
        int port = enterDoc.RootElement.GetProperty("port").GetInt32();

        // ---------- 3) TCP ----------
        using var client = new TcpClient();
        await client.ConnectAsync(host, port).ConfigureAwait(false);
        client.NoDelay = true;
        var stream = client.GetStream();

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

        // 心跳
        _ = Task.Run(async () =>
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

        Console.WriteLine($"[bot] 已进场景，开始{(mode == "combat" ? "自动战斗" : "走动")}");

        if (_interpEnabled)
            _ = Task.Run(() => InterpLoopAsync(cts.Token));

        if (mode == "combat")
            await CombatLoopAsync(stream, playerId, intervalMs, radius, cts.Token).ConfigureAwait(false);
        else
            await WanderLoopAsync(stream, accountId, intervalMs, radius, cts.Token).ConfigureAwait(false);

        try { cts.Cancel(); } catch { }
        try { await recvTask.ConfigureAwait(false); } catch { }

        PrintStats(mode);
        return Stats.Errors > 0 ? 1 : 0;
    }

    // ---------------------------------------------------------------- 模式

    private static async Task WanderLoopAsync(NetworkStream stream, long accountId, int intervalMs, int radius, CancellationToken ct)
    {
        var rng = new Random((int)(accountId & 0x7FFFFFFF));

        while (!ct.IsCancellationRequested)
        {
            float x = (float)(rng.NextDouble() * radius * 2 - radius);
            float z = (float)(rng.NextDouble() * radius * 2 - radius);

            await SendAsync(stream, Msg.ReqMoveTo, new ReqMoveTo { X = x, Z = z }).ConfigureAwait(false);

            try { await Task.Delay(intervalMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// 自动战斗：找最近的怪 → 靠近 → 普攻/技能 → 附近有掉落就捡。
    /// </summary>
    private static async Task CombatLoopAsync(NetworkStream stream, long playerId, int intervalMs, int radius, CancellationToken ct)
    {
        var rng = new Random((int)(playerId & 0x7FFFFFFF));
        const int castSkill = 1001;      // 火球术
        long lastCastMs = 0;
        long lastAttackMs = 0;
        long castUntilMs = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // ① 附近有掉落 → 先捡
                var drop = NearestEntity(kind: 3, maxDist: 4f);
                if (drop != null)
                {
                    await SendAsync(stream, Msg.ReqPickup, new ReqPickup { DropWorldId = drop.WorldId }).ConfigureAwait(false);
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }

                // ② 找最近的活怪
                var mob = NearestMonster(aliveOnly: true, maxDist: 40f);
                if (mob == null)
                {
                    float wx = (float)(rng.NextDouble() * radius * 2 - radius);
                    float wz = (float)(rng.NextDouble() * radius * 2 - radius);
                    await SendAsync(stream, Msg.ReqMoveTo, new ReqMoveTo { X = wx, Z = wz }).ConfigureAwait(false);
                    await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                    continue;
                }

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                float dist = Dist(_selfX, _selfZ, mob.X, mob.Z);

                // ③ 读条期间不要移动（服务端判定"移动 = 打断读条"）
                if (now < castUntilMs)
                {
                    await Task.Delay(120, ct).ConfigureAwait(false);
                    continue;
                }

                if (dist > 2.2f)
                {
                    // 直接走到怪身上：服务端到达后会停下，近战判定必然成立
                    await SendAsync(stream, Msg.ReqMoveTo, new ReqMoveTo { X = mob.X, Z = mob.Z }).ConfigureAwait(false);

                    // 只在 6~24 米之间放远程技能（贴近了放技能会白占 GCD）
                    if (dist > 6f && dist < 24f && now - lastCastMs > 3000)
                    {
                        lastCastMs = now;
                        castUntilMs = now + 1700;    // 火球读条 1.5s
                        await SendAsync(stream, Msg.ReqCast, new ReqCast
                        {
                            SkillId = castSkill,
                            TargetWorldId = mob.WorldId,
                        }).ConfigureAwait(false);
                    }
                }
                else
                {
                    if (now - lastAttackMs > 600)
                    {
                        lastAttackMs = now;
                        await SendAsync(stream, Msg.ReqAttack, new ReqAttack { TargetWorldId = mob.WorldId }).ConfigureAwait(false);
                    }
                }

                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Stats.Errors++;
                Console.WriteLine($"[bot] combat loop error: {ex.Message}");
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }
    private static EntitySnapshot NearestMonster(bool aliveOnly, float maxDist)
    {
        EntitySnapshot best = null;
        float bestSq = maxDist * maxDist;

        foreach (var e in World.Values)
        {
            if (e.Kind != 2) continue;                 // EntityKind.Monster
            if (aliveOnly && e.Hp <= 0) continue;

            float d = DistSq(_selfX, _selfZ, e.X, e.Z);
            if (d < bestSq) { bestSq = d; best = e; }
        }

        return best;
    }

    private static EntitySnapshot NearestEntity(byte kind, float maxDist)
    {
        EntitySnapshot best = null;
        float bestSq = maxDist * maxDist;

        foreach (var e in World.Values)
        {
            if (e.Kind != kind) continue;

            float d = DistSq(_selfX, _selfZ, e.X, e.Z);
            if (d < bestSq) { bestSq = d; best = e; }
        }

        return best;
    }

    private static float DistSq(float ax, float az, float bx, float bz)
    {
        float dx = ax - bx;
        float dz = az - bz;
        return dx * dx + dz * dz;
    }

    private static float Dist(float ax, float az, float bx, float bz) => MathF.Sqrt(DistSq(ax, az, bx, bz));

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

        try { await stream.WriteAsync(buf.AsMemory(0, n)).ConfigureAwait(false); }
        catch (Exception ex) { Console.WriteLine($"[bot] send error: {ex.Message}"); }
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
                if (m.WorldId == _selfWorldId) { _selfX = m.X; _selfZ = m.Z; }
                break;

            case ResEntityStates m:
            {
                Stats.EntityStates++;
                var states = m.States ?? Array.Empty<EntityState>();
                for (int i = 0; i < states.Length; i++)
                {
                    var st = states[i];
                    if (!World.TryGetValue(st.WorldId, out var e)) continue;

                    e.X = st.Xcm / 100f;
                    e.Z = st.Zcm / 100f;
                    if ((st.Flags & (byte)EntityStateFlags.Hp) != 0) e.Hp = st.Hp;
                    if (st.WorldId == _selfWorldId) { _selfX = e.X; _selfZ = e.Z; }

                    if (_interpEnabled)
                    {
                        long now = Environment.TickCount64;
                        var interp = Interp.GetOrAdd(st.WorldId, _ => new SnapshotInterpolator());
                        interp.Push(now, m.ServerTick, e.X, e.Z, st.Dir / 100f);
                    }
                }
                break;
            }

            case ResEntityEnter m:
                Stats.EntityEnter++;
                if (m.Entity != null)
                {
                    Upsert(m.Entity);
                    if (_interpEnabled)
                    {
                        Interp.TryRemove(m.Entity.WorldId, out _);
                        InterpReset[m.Entity.WorldId] = Environment.TickCount64;   // 重新累积，避免跨视野插值
                    }
                }
                break;

            case ResEntityLeave m:
                Stats.EntityLeave++;
                World.TryRemove(m.WorldId, out _);
                if (_interpEnabled)
                {
                    Interp.TryRemove(m.WorldId, out _);
                    InterpReset[m.WorldId] = Environment.TickCount64;
                }
                break;

            case ResEnterAOI m:
            {
                Stats.EnterAoi++;
                World.Clear();
                var arr = m.Entities ?? Array.Empty<EntityView>();
                foreach (var e in arr) Upsert(e);
                Console.WriteLine($"[bot] AOI 首帧：视野内 {arr.Length} 个实体（怪 {arr.Count(e => e.Kind == 2)} 掉落 {arr.Count(e => e.Kind == 3)}）");
                break;
            }

            case ResSyncStatus m:
                Stats.SyncStatus++;
                _selfX = m.X;
                _selfZ = m.Z;
                break;

            case ResHeartbeat _:
                Stats.Heartbeat++;
                break;

            case ResAuth m:
                if (m.Code != 0) Stats.Errors++;
                break;

            case ResPlayerList m:
                _listTcs?.TrySetResult(m);
                break;

            case ResSelectPlayer m:
                if (m.Code != 0) Stats.Errors++;
                break;

            case ResEnterScene m:
                _selfWorldId = m.WorldId;
                _selfX = m.X;
                _selfZ = m.Z;
                if (m.Code != 0) Stats.Errors++;
                break;

            case ResPlayerVitals m:
                _selfHp = m.Hp; _selfMaxHp = m.MaxHp;
                _selfMp = m.Mp; _selfMaxMp = m.MaxMp;
                break;

            // ---------------- 战斗 ----------------

            case ResMonsterState m:
            {
                Stats.MonsterState++;
                if (World.TryGetValue(m.WorldId, out var e))
                {
                    e.X = m.X; e.Z = m.Z; e.Hp = m.Hp; e.MaxHp = m.MaxHp;
                }
                else
                {
                    World[m.WorldId] = new EntitySnapshot
                    {
                        WorldId = m.WorldId, Kind = 2,
                        X = m.X, Z = m.Z, Hp = m.Hp, MaxHp = m.MaxHp,
                    };
                }
                break;
            }

            case ResCast m:
                if (m.Code == 0) Stats.CastOk++;
                else { Stats.CastFail++; }
                break;

            // 战斗表现现在走批量包；Stats 口径保持不变，方便和旧日志对比
            case ResCombatBatch m:
            {
                var evts = m.Events;
                if (evts == null) break;

                for (int i = 0; i < evts.Length; i++)
                {
                    var e = evts[i];
                    switch (e.Kind)
                    {
                        case CombatEventKind.Damage:
                            if (e.AttackerWorldId == _selfWorldId) Stats.DamageDealt += e.Amount;
                            if (e.TargetWorldId == _selfWorldId)
                            {
                                Stats.DamageTaken += e.Amount;
                                _selfHp = e.TargetHp;
                            }
                            if (e.TargetWorldId != _selfWorldId && World.TryGetValue(e.TargetWorldId, out var te2))
                            {
                                te2.Hp = e.TargetHp;
                                if (e.TargetHp <= 0) World.TryRemove(e.TargetWorldId, out _);
                            }
                            break;

                        case CombatEventKind.Heal:
                            if (e.TargetWorldId == _selfWorldId) _selfHp = e.TargetHp;
                            break;
                    }
                }
                break;
            }

            case ResCastStart _:
                break;

            case ResCastInterrupt _:
                break;

            case ResDamage m:
                if (m.AttackerWorldId == _selfWorldId) Stats.DamageDealt += m.Damage;
                if (m.TargetWorldId == _selfWorldId)
                {
                    Stats.DamageTaken += m.Damage;
                    _selfHp = m.TargetHp;
                }
                if (m.TargetWorldId != _selfWorldId && World.TryGetValue(m.TargetWorldId, out var te))
                {
                    te.Hp = m.TargetHp;
                    if (m.TargetHp <= 0) World.TryRemove(m.TargetWorldId, out _);
                }
                break;

            case ResHeal m:
                if (m.TargetWorldId == _selfWorldId) _selfHp = m.TargetHp;
                break;

            case ResAuraChange _:
                break;

            case ResDeath m:
                if (m.KillerWorldId == _selfWorldId) Stats.Kills++;
                World.TryRemove(m.WorldId, out _);

                if (m.WorldId == _selfWorldId)
                {
                    Stats.Errors++;   // Bot 死了算异常（M2 没有复活流程）
                    Console.WriteLine("[bot] 我死了");
                }
                break;

            case ResPickup m:
                if (m.Code == 0)
                {
                    Stats.Pickups++;
                    Console.WriteLine($"[bot] 拾取 tid={m.Tid} x{m.Num}");
                }
                break;

            case ResExpGain m:
                Stats.ExpGain += m.Exp;
                if (m.LevelUp) { Stats.LevelUps++; Console.WriteLine($"[bot] 升级！Lv{m.Level}"); }
                break;

            case NotifyKick m:
                Console.WriteLine($"[bot] 被踢：{m.Message}");
                Stats.Errors++;
                break;
        }
    }

    private static void Upsert(EntityView v)
    {
        if (v.Kind == 0 && v.WorldId != 0 && v.PlayerId != 0)
        {
            // 自己的实体：记录 worldId（ResEnterScene 也会给，双保险）
            if (_selfWorldId == 0) _selfWorldId = v.WorldId;
        }

        World[v.WorldId] = new EntitySnapshot
        {
            WorldId = v.WorldId,
            Kind = v.Kind,
            X = v.X,
            Z = v.Z,
            Hp = v.Hp,
            MaxHp = v.MaxHp,
            Tid = v.Tid,
            Num = v.Num,
            Name = v.Name,
        };
    }

    /// <summary>无头插值验证：60Hz 采样，统计跳变/外推，可选输出 CSV。</summary>
    private static async Task InterpLoopAsync(CancellationToken ct)
    {
        var last = new Dictionary<long, (float X, float Z, long Frame)>();
        long frames = 0, samples = 0, extrap = 0, jumps = 0;
        float maxJump = 0f;
        long maxJumpId = 0;
        long csvId = 0;
        long csvLastWriteFrame = 0;

        StreamWriter csv = null;
        string csvPath = Environment.GetEnvironmentVariable("MMO_INTERP_CSV");
        if (!string.IsNullOrEmpty(csvPath))
        {
            try
            {
                csv = new StreamWriter(csvPath, false, new UTF8Encoding(false));
                csv.WriteLine("tMs,worldId,rawX,rawZ,interpX,interpZ,extrap");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[interp] CSV 打开失败: {ex.Message}");
                csv = null;
            }
        }

        long start = Environment.TickCount64;
        long nextLog = start + 5000;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(16, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }

                long now = Environment.TickCount64;
                frames++;

                foreach (var kv in Interp)
                {
                    // 只统计"最近仍在更新"的实体；静止实体没有状态包，不代表插值抖动
                    if (now - kv.Value.LastRecvMs > 300) continue;

                    // 刚重新进入视野的实体：前 500ms 不参与跳变统计
                    if (InterpReset.TryGetValue(kv.Key, out long resetAt))
                    {
                        if (now - resetAt < 500) continue;
                        InterpReset.TryRemove(kv.Key, out _);
                    }

                    if (!kv.Value.TrySample(now, out float x, out float z, out _, out bool ex)) continue;
                    samples++;
                    if (ex) extrap++;

                    if (last.TryGetValue(kv.Key, out var prev) && prev.Frame == frames - 1)
                    {
                        float dx = x - prev.X, dz = z - prev.Z;
                        float d = MathF.Sqrt(dx * dx + dz * dz);
                        if (d > maxJump) { maxJump = d; maxJumpId = kv.Key; }
                        if (d > 1.0f) jumps++;
                    }
                    last[kv.Key] = (x, z, frames);

                    if (csv != null && (kv.Key == csvId || csvId == 0))
                    {
                        csvId = kv.Key;
                        csvLastWriteFrame = frames;
                        if (World.TryGetValue(kv.Key, out var raw))
                            csv.WriteLine($"{now - start},{kv.Key},{raw.X:F3},{raw.Z:F3},{x:F3},{z:F3},{(ex ? 1 : 0)}");
                    }
                }

                // CSV 跟随一个活跃实体；它离开视野/静止后换一个
                if (csv != null && csvId != 0 && frames - csvLastWriteFrame > 30) csvId = 0;

                if (now >= nextLog)
                {
                    Console.WriteLine($"[interp] frames={frames} entities={Interp.Count} samples={samples} " +
                                      $"maxJump={maxJump:F2}m(id={maxJumpId}) jumps={jumps} extrap={extrap}");
                    nextLog = now + 5000;
                }
            }
        }
        finally
        {
            csv?.Dispose();
        }
    }

    private static void PrintStats(string mode)
    {
        Console.WriteLine("================ Bot 统计 ================");
        Console.WriteLine($"  模式          {mode}");
        Console.WriteLine($"  收包总数      {Stats.RecvTotal}");
        Console.WriteLine($"  ResMoveTo     {Stats.MoveTo}");
        Console.WriteLine($"  聚合状态包    {Stats.EntityStates}");
        Console.WriteLine($"  EntityEnter   {Stats.EntityEnter}");
        Console.WriteLine($"  EntityLeave   {Stats.EntityLeave}");
        Console.WriteLine($"  AOI 首帧      {Stats.EnterAoi}");
        Console.WriteLine($"  怪物状态包    {Stats.MonsterState}");
        Console.WriteLine($"  施法成功/失败 {Stats.CastOk}/{Stats.CastFail}");
        Console.WriteLine($"  造成伤害      {Stats.DamageDealt}");
        Console.WriteLine($"  承受伤害      {Stats.DamageTaken}");
        Console.WriteLine($"  击杀          {Stats.Kills}");
        Console.WriteLine($"  拾取          {Stats.Pickups}");
        Console.WriteLine($"  获得经验      {Stats.ExpGain}（升级 {Stats.LevelUps} 次）");
        Console.WriteLine($"  错误          {Stats.Errors}");
        Console.WriteLine("==========================================");
    }
}
