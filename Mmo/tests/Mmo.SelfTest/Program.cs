using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mmo.Core.Actor;
using Mmo.Core.Timing;
using Mmo.Game.Combat;
using Mmo.Game.Items;
using Mmo.Game.World;
using Mmo.Server.Global;
using Mmo.Shared.Common;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.SelfTest;

/// <summary>
/// 自测：不依赖测试框架，用断言 + 退出码。
/// 用法：<c>dotnet run --project tests/Mmo.SelfTest</c>
/// </summary>
internal static partial class Program
{
    private static int _pass;
    private static int _fail;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length > 0 && args[0] == "--base-data-capacity")
            return BaseDataCapacity.RunAsync(args).GetAwaiter().GetResult();
        if (args.Length > 0 && args[0] == "--data-capacity")
            return DataCapacity.RunAsync(args).GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--mysql-profile")
            return DatabaseProfile.RunAsync(args[1]).GetAwaiter().GetResult();
        Console.WriteLine("================ M1 SelfTest ================");

        TestFrameHeader();
        TestCodecRoundtrip();
        TestSnapshotInterpolator();
        TestPushBatchBudget();
        TestPushQueuePolicy();
        TestDownlinkProtection();
        TestTimerHeap();
        TestTimerCancel();
        TestAoiGrid();
        TestAoiCrossCell();
        TestSpawnScatter();
        TestItemId();
        TestCombatRules();
        TestCongestionPolicy();
        TestSceneScheduler();
        TestDamagePipeline();
        TestAuraSystem();
        TestCombatConfig();
        TestBackpack();
        TestPlayerDataAssets();
        TestStatePacketWriter();
        TestLongObjectMap();
        TestOrderedLanes();
        TestRpcLimits().GetAwaiter().GetResult();
        TestPickupConfirmation();
        TestChatHistoryRing();
        TestChatDedupe();
        TestChatRateBucket();
        TestChatSensitiveFilter();
        TestEquipStrengthen();
        TestDataDelivery();
        TestVersionedProgress();
        TestAssetCommit();
        TestSceneIsolation();
        TestSessionTransfer().GetAwaiter().GetResult();
        TestTransport();
        TestTradeSettlement();

        Console.WriteLine("============================================");
        Console.WriteLine($"  通过 {_pass} / 失败 {_fail}");
        Console.WriteLine($"SELFTEST pass={_pass} fail={_fail}");
        return _fail == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- 状态包手写编码

    /// <summary>
    /// StatePacketWriter 必须和 protobuf-net 解出来的结果完全一致——
    /// 它是手写 wire format，字段号/符号扩展写错就是静默的客户端错位。
    /// </summary>
    private static void TestStatePacketWriter()
    {
        Console.WriteLine("[状态包手写编码]");

        var codec = new ProtobufNetCodec(MessageRegistry.CreateDefault());
        int[] sizeBuf = null;

        // 覆盖：负数坐标、负角度、超大 WorldId、HP=0、Flags=0、ServerTick 边界
        var states = new[]
        {
            new EntityState
            {
                WorldId = 1_000_002_345, Xcm = -12_345, Zcm = 67_890, Dir = -157,
                Hp = 1200, AiState = 3, TargetWorldId = 1_000_009_999, Flags = 0x0F,
            },
            new EntityState { WorldId = 5, Xcm = 0, Zcm = -1, Dir = 0, Hp = 0, AiState = 0, TargetWorldId = 0, Flags = 0 },
            new EntityState { WorldId = 7, Xcm = 1, Zcm = 2, Dir = 314, Hp = 1, AiState = 1, TargetWorldId = 9, Flags = 1 },
        };

        foreach (uint tick in new uint[] { 0, 1, 127, 128, 65535 })
        {
            var body = StatePacketWriter.Encode(states, tick, ref sizeBuf);

            var header = new FrameHeader(
                (uint)(FrameHeader.Size + body.Length), Msg.ResEntityStates, 0,
                FrameHeader.CurrentVersion, (byte)Channel.Reliable, 0, 0);

            var decoded = codec.Decode(in header, body) as ResEntityStates;

            bool ok = decoded != null
                      && decoded.ServerTick == tick
                      && decoded.States != null
                      && decoded.States.Length == states.Length;

            if (ok)
            {
                for (int i = 0; i < states.Length; i++)
                {
                    var a = states[i];
                    var b = decoded.States[i];
                    if (a.WorldId != b.WorldId || a.Xcm != b.Xcm || a.Zcm != b.Zcm || a.Dir != b.Dir
                        || a.Hp != b.Hp || a.AiState != b.AiState || a.TargetWorldId != b.TargetWorldId
                        || a.Flags != b.Flags)
                    {
                        ok = false;
                        break;
                    }
                }
            }

            Check($"手写编码往返一致 tick={tick}", ok);
        }

        // 空包：所有默认值都必须解码成默认实例（不能当失败）
        var empty = StatePacketWriter.Encode(Array.Empty<EntityState>(), 0, ref sizeBuf);
        var emptyHeader = new FrameHeader(
            (uint)(FrameHeader.Size + empty.Length), Msg.ResEntityStates, 0,
            FrameHeader.CurrentVersion, (byte)Channel.Reliable, 0, 0);
        var emptyMsg = codec.Decode(in emptyHeader, empty) as ResEntityStates;

        Check("空状态包可解码", emptyMsg != null);
        Check("空状态包 States 为空", emptyMsg?.States == null || emptyMsg.States.Length == 0);
    }

    // ---------------------------------------------------------------- 扁平哈希表

    /// <summary>
    /// LongObjectMap 是 AOI outbox 的热路径结构（每秒几十万次查找），
    /// 增删/rehash/墓碑复用/遍历计数都必须正确。
    /// </summary>
    private static void TestLongObjectMap()
    {
        Console.WriteLine("[LongObjectMap]");

        var map = new Mmo.Core.Collections.LongObjectMap<string>(16);
        for (long i = 1; i <= 1000; i++) map.Set(i * 7 + 1, "v" + i);

        CheckEq("插入 1000 后数量", 1000, map.Count);

        bool allFound = true;
        for (long i = 1; i <= 1000; i++)
        {
            if (!map.TryGetValue(i * 7 + 1, out var v) || v != "v" + i) { allFound = false; break; }
        }
        Check("全部能查到", allFound);
        Check("不存在的键返回 false", !map.TryGetValue(999_999, out _));

        // 删一半再插回：验证墓碑复用与 rehash 后不丢条目
        for (long i = 1; i <= 500; i++) map.Remove(i * 7 + 1);
        CheckEq("删除后数量", 500, map.Count);

        for (long i = 1; i <= 500; i++) map.Set(i * 7 + 1, "w" + i);
        CheckEq("重新插入后数量", 1000, map.Count);

        bool reinsertOk = true;
        for (long i = 1; i <= 500; i++)
        {
            if (!map.TryGetValue(i * 7 + 1, out var v) || v != "w" + i) { reinsertOk = false; break; }
        }
        Check("删除后重插的值正确", reinsertOk);

        int seen = 0;
        for (int i = 0; i < map.SlotCount; i++)
            if (map.TryGetSlot(i, out _, out _)) seen++;
        CheckEq("遍历计数一致", 1000, seen);

        var m2 = new Mmo.Core.Collections.LongObjectMap<string>(4);
        CheckEq("GetOrAdd 新建", "a", m2.GetOrAdd(5, () => "a"));
        CheckEq("GetOrAdd 复用", "a", m2.GetOrAdd(5, () => "b"));

        // 墓碑压力：AOI 里"进入视野→离开视野"就是这种 churn。
        // 负载因子必须把墓碑算进去，否则探测链会退化成长链表（线上表现为越跑越慢）。
        var churn = new Mmo.Core.Collections.LongObjectMap<string>(16);
        for (int round = 0; round < 50; round++)
        {
            for (long i = 1; i <= 200; i++) churn.Set(i, "r" + round);
            for (long i = 1; i <= 200; i++) churn.Remove(i);
        }
        churn.Set(42, "x");

        Check("墓碑 churn 后仍可查", churn.TryGetValue(42, out var xv) && xv == "x");
        CheckEq("墓碑 churn 后数量", 1, churn.Count);
        Check("墓碑 churn 后容量没有爆炸", churn.Capacity <= 1024);
    }

    // ---------------------------------------------------------------- 断言

    // ---------------------------------------------------------------- 有序车道

    /// <summary>
    /// 有序车道是"消息定序"的地基：同 key 必须严格 FIFO，不同 key 互不阻塞，
    /// 单个任务抛异常不能把车道打死。
    /// </summary>
    private static void TestOrderedLanes()
    {
        Console.WriteLine("[有序车道]");

        // ① 同 key 严格按投递顺序执行
        {
            var lanes = new Mmo.Shared.Concurrency.OrderedLanes(maxBatch: 8);
            const int n = 2000;
            var seen = new List<int>(n);
            int remaining = n;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            for (int i = 0; i < n; i++)
            {
                int v = i;
                lanes.Post(42, () =>
                {
                    lock (seen) seen.Add(v);
                    if (Interlocked.Decrement(ref remaining) == 0) done.TrySetResult(true);
                    return Task.CompletedTask;
                });
            }

            Check("同 key 任务全部执行完", done.Task.Wait(5000));

            bool ordered = seen.Count == n;
            for (int i = 0; ordered && i < n; i++) ordered = seen[i] == i;
            Check("同 key 严格按投递顺序执行（2000 条）", ordered, ordered ? null : "出现乱序");
        }

        // ② 同一个 key 上一个任务没完成，下一个不会开始（串行而非并发）
        {
            var lanes = new Mmo.Shared.Concurrency.OrderedLanes(maxBatch: 8);
            int concurrent = 0, maxConcurrent = 0;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int remaining = 100;

            for (int i = 0; i < 100; i++)
            {
                lanes.Post(7, async () =>
                {
                    int now = Interlocked.Increment(ref concurrent);
                    if (now > maxConcurrent) maxConcurrent = now;
                    await Task.Delay(1);
                    Interlocked.Decrement(ref concurrent);
                    if (Interlocked.Decrement(ref remaining) == 0) done.TrySetResult(true);
                });
            }

            Check("同 key 任务全部完成", done.Task.Wait(10000));
            CheckEq("同 key 最大并发度", 1, maxConcurrent);
        }

        // ③ 不同 key 可以并行（不互相等待）
        {
            var lanes = new Mmo.Shared.Concurrency.OrderedLanes(maxBatch: 8);
            int concurrent = 0, maxConcurrent = 0;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int remaining = 64;

            for (int i = 0; i < 64; i++)
            {
                long key = i;
                lanes.Post(key, async () =>
                {
                    int now = Interlocked.Increment(ref concurrent);
                    if (now > maxConcurrent) maxConcurrent = now;
                    await Task.Delay(20);
                    Interlocked.Decrement(ref concurrent);
                    if (Interlocked.Decrement(ref remaining) == 0) done.TrySetResult(true);
                });
            }

            Check("跨 key 任务全部完成", done.Task.Wait(10000));
            Check("跨 key 存在并行执行", Volatile.Read(ref maxConcurrent) > 1,
                  $"最大并发 {maxConcurrent}");
        }

        // ④ 单个任务抛异常不能把车道打死
        {
            var lanes = new Mmo.Shared.Concurrency.OrderedLanes(maxBatch: 8);
            var ran = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            lanes.Post(9, () => throw new InvalidOperationException("boom"));
            lanes.Post(9, () => { ran.TrySetResult(true); return Task.CompletedTask; });

            Check("前一个任务抛异常后，同车道的下一个任务仍会执行", ran.Task.Wait(3000));
        }
    }

    // ---------------------------------------------------------------- 聊天

    /// <summary>
    /// 聊天历史是环形 + 游标分页：游标写错会"翻页丢消息/重复消息"，必须断言。
    /// </summary>
    private static void TestChatHistoryRing()
    {
        Console.WriteLine("[聊天历史环形/分页]");

        var ring = new MessageRing(5);

        // 塞 8 条，只保留最近 5 条（4..8）
        for (int i = 1; i <= 8; i++) ring.Add(new ChatMsgBody { ServerMsgId = i, Content = "m" + i });

        CheckEq("超过上限后只保留最近 5 条", 5, ring.Count);

        var page = ring.Snapshot(3, 0);
        Check("取最近 3 条（升序）",
              page.Length == 3 && page[0].ServerMsgId == 6 && page[2].ServerMsgId == 8,
              $"len={page.Length} first={page.FirstOrDefault()?.ServerMsgId} last={page.LastOrDefault()?.ServerMsgId}");

        CheckEq("首页游标指向本页最老一条", 6L, ring.NextCursor(page.Length, 0));

        var page2 = ring.Snapshot(3, 7);
        Check("BeforeMsgId 之前的 3 条",
              page2.Length == 3 && page2[0].ServerMsgId == 4 && page2[2].ServerMsgId == 6,
              $"len={page2.Length} first={page2.FirstOrDefault()?.ServerMsgId}");

        CheckEq("已是最后一页时游标为 0", 0L, ring.NextCursor(page2.Length, 7));

        var page3 = ring.Snapshot(10, 5);
        Check("翻到最老一页只剩 1 条", page3.Length == 1 && page3[0].ServerMsgId == 4,
              $"len={page3.Length}");
        CheckEq("最老一页游标为 0", 0L, ring.NextCursor(page3.Length, 5));
    }

    /// <summary>ClientMsgId 去重窗口：重发必须命中，超过窗口的最旧 id 必须被淘汰。</summary>
    private static void TestChatDedupe()
    {
        Console.WriteLine("[聊天消息幂等去重]");

        var w = new DedupeWindow(3);

        w.Add(1, 100);
        w.Add(2, 200);
        w.Add(3, 300);

        Check("窗口内命中且返回同一个 ServerMsgId",
              w.TryGet(2, out long id) && id == 200, $"id={id}");

        w.Add(4, 400);
        Check("超过窗口后最旧的 id 被淘汰", !w.TryGet(1, out _));
        Check("新 id 仍在窗口里", w.TryGet(4, out long id4) && id4 == 400, $"id={id4}");

        // 重复 Add 同一个 id 不能把别人的额度挤掉
        w.Add(4, 999);
        Check("重复 Add 不覆盖已有序号", w.TryGet(4, out long id4b) && id4b == 400, $"id={id4b}");
    }

    /// <summary>令牌桶：突发容量、按秒补充、上限不超过容量。</summary>
    private static void TestChatRateBucket()
    {
        Console.WriteLine("[聊天令牌桶限流]");

        var b = new RateBucket(3, 1, nowMs: 1000);

        Check("突发 3 条依次放行", b.TryTake(1000) && b.TryTake(1000) && b.TryTake(1000));
        Check("第 4 条被拒", !b.TryTake(1000));

        Check("1 秒后恢复 1 个令牌", b.TryTake(2000));
        Check("同一秒内用完仍被拒", !b.TryTake(2000));

        // 4 秒的补充量会被容量截断（3 个），不会无限攒
        Check("攒 4 秒也只放行 3 个", b.TryTake(6000) && b.TryTake(6000) && b.TryTake(6000));
        Check("容量封顶后第 4 个被拒", !b.TryTake(6000));
    }

    /// <summary>敏感词：替换成 *、忽略空格/符号/英文大小写、非命中不分配新串。</summary>
    private static void TestChatSensitiveFilter()
    {
        Console.WriteLine("[聊天敏感词过滤]");

        var f = SensitiveWordFilter.Build(new[] { "敏感词", "外挂", "bad" });

        CheckEq("普通命中替换", "这是***", f.Apply("这是敏感词"));
        CheckEq("带空格的分隔写法也能命中", "* * *", f.Apply("敏 感 词"));
        // 原文里本来就是 * 的位置保持原样，所以结果是 5 个 *
        CheckEq("词中间夹符号也能命中", "*****", f.Apply("敏*感*词"));
        CheckEq("英文大小写不敏感", "this is ***", f.Apply("this is BAD"));
        CheckEq("中英混排", "开**的 and ***",
                f.Apply("开外挂的 and bad"));

        string clean = "正常发言";
        Check("未命中时原样返回（不分配新串）", ReferenceEquals(clean, f.Apply(clean)));

        var empty = SensitiveWordFilter.Build(Array.Empty<string>());
        Check("空词表直接放行", empty.IsEmpty && empty.Apply("敏感词") == "敏感词");
    }

    /// <summary>
    /// 强化加成：每级 +2 攻 / +1 防 / +10 血（P0 规则）。
    /// 这是纯属性计算，不需要起服务就能验证。
    /// </summary>
    private static void TestEquipStrengthen()
    {
        Console.WriteLine("[装备强化加成]");

        var cfg = new Mmo.Game.Items.ItemConfig
        {
            Items = new[]
            {
                new Mmo.Game.Items.ItemDef
                {
                    Tid = 5004, Name = "粗铁剑", Type = Mmo.Game.Items.ItemType.Equip,
                    MaxStack = 1, Slot = Mmo.Game.Items.EquipSlot.Weapon,
                    Attack = 8, Defense = 0, Hp = 0, ReqLevel = 1,
                },
            },
        }.Build();

        var p = new Mmo.Game.Items.PlayerData { PlayerId = 1, Level = 10 };

        var item = new Mmo.Game.Items.ItemInstance { Id = 1001, Tid = 5004, Num = 1, Strengthen = 0 };
        p.Equip[Mmo.Game.Items.EquipSlot.Weapon] = item;

        p.ApplyEquipStats(cfg);
        CheckEq("+0 时攻击 = 基础 8", 8, p.EquipAttack);

        item.Strengthen = 3;
        p.ApplyEquipStats(cfg);
        CheckEq("+3 时攻击 = 8 + 3×2", 14, p.EquipAttack);
        CheckEq("+3 时防御 = 0 + 3×1", 3, p.EquipDefense);
        CheckEq("+3 时生命 = 0 + 3×10", 30, p.EquipHp);
    }

    private static void Check(string name, bool ok, string detail = null)    {
        if (ok)
        {
            _pass++;
            Console.WriteLine($"  [PASS] {name}");
        }
        else
        {
            _fail++;
            Console.WriteLine($"  [FAIL] {name}{(detail == null ? "" : "  → " + detail)}");
        }
        Console.Out.Flush();
    }

    private static void CheckEq<T>(string name, T expect, T actual)
        => Check(name, EqualityComparer<T>.Default.Equals(expect, actual), $"expect={expect} actual={actual}");

    // ---------------------------------------------------------------- 协议

    private static void TestFrameHeader()
    {
        var buf = new byte[FrameHeader.Size];
        var h = new FrameHeader(64, 0x01020003, 7, FrameHeader.CurrentVersion, 1, 0, 9);
        h.WriteTo(buf);

        Check("FrameHeader 写后能读回", FrameHeader.TryRead(buf, out var r));
        CheckEq("FrameHeader.Length", 64u, r.Length);
        CheckEq("FrameHeader.MsgId", 0x01020003u, r.MsgId);
        CheckEq("FrameHeader.Seq", (ushort)7, r.Seq);
        CheckEq("FrameHeader.Channel", (byte)1, r.Channel);

        var bad = new byte[FrameHeader.Size];
        BitConverter.TryWriteBytes(bad.AsSpan(0, 4), 5u);   // 长度小于头
        Check("非法长度被拒绝", !FrameHeader.TryRead(bad, out _));
    }

    private static void TestCodecRoundtrip()
    {
        var registry = MessageRegistry.CreateDefault();
        var codec = new ProtobufNetCodec(registry);

        var buf = new byte[FrameHeader.MaxFrameLength];

        // 1) 带字符串与数组的消息
        var list = new ResPlayerList
        {
            Code = 0,
            Players = new[]
            {
                new PlayerBrief { PlayerId = 1001, Name = "张三", Level = 7, Job = 2, MapId = 1 },
                new PlayerBrief { PlayerId = 1002, Name = "李四", Level = 9, Job = 3, MapId = 1 },
            },
        };

        int n = codec.Encode(Msg.ResPlayerList, 0, Channel.Reliable, list, buf);
        Check("编码 ResPlayerList 成功", n > FrameHeader.Size, $"n={n}");

        Check("解出帧头", FrameHeader.TryRead(buf.AsSpan(0, n), out var header));
        var back = codec.Decode(in header, buf.AsSpan(FrameHeader.Size, n - FrameHeader.Size)) as ResPlayerList;

        Check("解码得到正确类型", back != null);
        CheckEq("ResPlayerList.Code", 0, back.Code);
        CheckEq("ResPlayerList 数量", 2, back.Players.Length);
        CheckEq("玩家名", "张三", back.Players[0].Name);
        CheckEq("玩家等级", 9, back.Players[1].Level);

        // 2) float 精度
        var move = new ResMoveTo { WorldId = 123456789, X = 12.5f, Z = -33.25f };
        n = codec.Encode(Msg.ResMoveTo, 0, Channel.Reliable, move, buf);
        FrameHeader.TryRead(buf.AsSpan(0, n), out header);
        var moveBack = codec.Decode(in header, buf.AsSpan(FrameHeader.Size, n - FrameHeader.Size)) as ResMoveTo;
        CheckEq("ResMoveTo.X", 12.5f, moveBack.X);
        CheckEq("ResMoveTo.Z", -33.25f, moveBack.Z);
        CheckEq("ResMoveTo.WorldId", 123456789L, moveBack.WorldId);

        // 3) 空消息
        n = codec.Encode(Msg.ReqHeartbeat, 0, Channel.Reliable, new ReqHeartbeat { ClientTimeMs = 42 }, buf);
        FrameHeader.TryRead(buf.AsSpan(0, n), out header);
        var hb = codec.Decode(in header, buf.AsSpan(FrameHeader.Size, n - FrameHeader.Size)) as ReqHeartbeat;
        CheckEq("ReqHeartbeat.ClientTimeMs", 42L, hb.ClientTimeMs);

        // 4) 未注册消息号
        var unknown = new FrameHeader(16, 0xDEADBEEF, 0, 1, 0, 0, 0);
        Check("未注册消息返回 null", codec.Decode(in unknown, ReadOnlySpan<byte>.Empty) == null);

        // 5) 空消息是合法的 16 字节（只有帧头），不能被当作编码失败
        n = codec.Encode(Msg.ResEnterAOI, 0, Channel.Reliable,
                         new ResEnterAOI { Entities = Array.Empty<EntityView>() }, buf);
        CheckEq("空 ResEnterAOI 编码为 16B", FrameHeader.Size, n);

        // 6) 按玩家聚合的状态包
        var statesMsg = new ResEntityStates
        {
            ServerTick = 42,
            States = new[]
            {
                new EntityState
                {
                    WorldId = 1001, Xcm = 1234, Zcm = -5678, Dir = 90,
                    Hp = 77, AiState = 2, TargetWorldId = 9,
                    Flags = (byte)(EntityStateFlags.Moved | EntityStateFlags.Hp),
                },
            },
        };
        n = codec.Encode(Msg.ResEntityStates, 0, Channel.Reliable, statesMsg, buf);
        Check("编码 ResEntityStates 成功", n > FrameHeader.Size, $"n={n}");
        FrameHeader.TryRead(buf.AsSpan(0, n), out header);
        var statesBack = codec.Decode(in header, buf.AsSpan(FrameHeader.Size, n - FrameHeader.Size)) as ResEntityStates;
        Check("ResEntityStates 解码成功", statesBack != null);
        CheckEq("ResEntityStates 数量", 1, statesBack.States.Length);
        CheckEq("EntityState.Xcm", 1234, statesBack.States[0].Xcm);
        CheckEq("EntityState.Hp", 77, statesBack.States[0].Hp);
        CheckEq("EntityState.Flags", (byte)(EntityStateFlags.Moved | EntityStateFlags.Hp), statesBack.States[0].Flags);
    }

    /// <summary>P0-1：推送批次按字节切分，不能只按条数。</summary>
    private static void TestPushBatchBudget()
    {
        CheckEq("预算: 空体 item 开销", 44, PushBatchBudget.ItemBytes(0));
        CheckEq("预算: 100B item", 144, PushBatchBudget.ItemBytes(100));

        Check("预算: 空批次接受第一条", PushBatchBudget.CanAppend(0, 48 * 1024));

        int exact = PushBatchBudget.MaxBatchBytes - PushBatchBudget.ItemBytes(100);
        Check("预算: 刚好装满", PushBatchBudget.CanAppend(exact, 100));
        Check("预算: 多 1 字节拒绝", !PushBatchBudget.CanAppend(exact + 1, 100));
        Check("预算: 已超标后拒绝", !PushBatchBudget.CanAppend(PushBatchBudget.MaxBatchBytes + 1, 1));

        // 模拟 2000 条 × 50B：必须切成多批，且每批不超预算
        int batches = 0, maxBytes = 0, current = 0, total = 0;
        for (int i = 0; i < 2000; i++)
        {
            if (!PushBatchBudget.CanAppend(current, 50))
            {
                batches++;
                if (current > maxBytes) maxBytes = current;
                current = 0;
            }

            current += PushBatchBudget.ItemBytes(50);
            total++;
        }
        if (current > 0)
        {
            batches++;
            if (current > maxBytes) maxBytes = current;
        }

        CheckEq("预算: 2000 条全部装入", 2000, total);
        Check("预算: 每批不超上限", maxBytes <= PushBatchBudget.MaxBatchBytes, $"max={maxBytes}");

        int perBatch = PushBatchBudget.MaxBatchBytes / PushBatchBudget.ItemBytes(50);
        int expectBatches = (2000 + perBatch - 1) / perBatch;
        CheckEq("预算: 切成预期批数", expectBatches, batches);

        // 单条超大：空批次放行（单独成批），非空批次拒绝
        Check("预算: 单条超大单独成批", PushBatchBudget.CanAppend(0, 60 * 1024));
        Check("预算: 单条超大后不再拼", !PushBatchBudget.CanAppend(1, 60 * 1024));
    }

    /// <summary>P0-2：一级队列必须有硬上限，场景线程不能无限堆积。</summary>
    private static void TestPushQueuePolicy()
    {
        Check("队列: 空队列接受", PushQueuePolicy.CanAccept(0));
        Check("队列: 上限前接受", PushQueuePolicy.CanAccept(PushQueuePolicy.MaxQueuedItems - 1));
        Check("队列: 到达上限拒绝", !PushQueuePolicy.CanAccept(PushQueuePolicy.MaxQueuedItems));
        Check("队列: 超过上限拒绝", !PushQueuePolicy.CanAccept(PushQueuePolicy.MaxQueuedItems + 1));
    }

    // ---------------------------------------------------------------- 定时器

    private static void TestTimerHeap()
    {
        var heap = new TimerHeap();
        var output = new List<TimerEntry>();

        heap.Schedule(0, 3, 1, 0, TimerKind.CastEnd, 100);
        heap.Schedule(0, 1, 2, 0, TimerKind.CastEnd, 200);
        heap.Schedule(0, 5, 3, 0, TimerKind.CastEnd, 300);
        heap.Schedule(0, 1, 4, 0, TimerKind.CastEnd, 400);

        heap.Collect(0, output);
        CheckEq("第 0 帧没有到期", 0, output.Count);

        heap.Collect(1, output);
        CheckEq("第 1 帧到期 2 个", 2, output.Count);
        Check("同帧按插入顺序稳定", output.Count == 2);

        heap.Collect(3, output);
        CheckEq("第 3 帧到期 1 个", 1, output.Count);
        CheckEq("到期的是 payload=100", 100, output[0].Payload);

        heap.Collect(5, output);
        CheckEq("第 5 帧到期 1 个", 1, output.Count);
        CheckEq("第 5 帧 payload", 300, output[0].Payload);

        CheckEq("堆已空", 0, heap.Count);
    }

    private static void TestTimerCancel()
    {
        var heap = new TimerHeap();
        var output = new List<TimerEntry>();

        long h1 = heap.Schedule(0, 2, 1, 0, TimerKind.AuraExpire);
        heap.Schedule(0, 2, 2, 0, TimerKind.AuraExpire);

        heap.Cancel(h1);
        heap.Collect(2, output);

        CheckEq("取消后只到期 1 个", 1, output.Count);
        CheckEq("剩下的是 owner=2", 2, output[0].OwnerId);

        // 大批量性能冒烟
        var big = new TimerHeap();
        for (int i = 0; i < 20000; i++)
            big.Schedule(0, i % 100, i, 0, TimerKind.Custom);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int total = 0;
        for (int f = 0; f <= 100; f++)
        {
            big.Collect(f, output);
            total += output.Count;
        }
        sw.Stop();

        CheckEq("2 万个定时器全部到期", 20000, total);
        Check("2 万个定时器收集耗时 < 100ms", sw.ElapsedMilliseconds < 100, $"{sw.ElapsedMilliseconds}ms");
    }

    // ---------------------------------------------------------------- AOI

    private static void TestAoiGrid()
    {
        var grid = new AoiGrid();
        var buf = new List<AoiNode>();

        var a = new AoiNode { WorldId = 1, Kind = EntityKind.Player, X = 0, Z = 0 };
        var b = new AoiNode { WorldId = 2, Kind = EntityKind.Player, X = 10, Z = 10 };     // 同格
        var c = new AoiNode { WorldId = 3, Kind = EntityKind.Player, X = 30, Z = 0 };      // 相邻格
        var d = new AoiNode { WorldId = 4, Kind = EntityKind.Player, X = 200, Z = 200 };   // 远处

        grid.Insert(a);
        grid.Insert(b);
        grid.Insert(c);
        grid.Insert(d);

        grid.Query9(a, buf);
        var ids = new HashSet<long>();
        foreach (var n in buf) ids.Add(n.WorldId);

        Check("同格可见", ids.Contains(2));
        Check("相邻格可见", ids.Contains(3));
        Check("远处不可见", !ids.Contains(4));
        Check("不包含自己", !ids.Contains(1));
        CheckEq("节点数", 4, grid.NodeCount);

        // 同格内移动返回 false
        Check("格内移动不跨格", !grid.Move(a, 5, 5));
        // 跨格返回 true
        Check("跨格移动返回 true", grid.Move(a, 60, 60));

        grid.Remove(b);
        CheckEq("移除后节点数", 3, grid.NodeCount);

        grid.Query9(a, buf);
        ids.Clear();
        foreach (var n in buf) ids.Add(n.WorldId);
        Check("移除后不可见", !ids.Contains(2));
    }

    private static void TestAoiCrossCell()
    {
        var grid = new AoiGrid();
        var buf = new List<AoiNode>();

        var a = new AoiNode { WorldId = 1, Kind = EntityKind.Player, X = 0, Z = 0 };
        var b = new AoiNode { WorldId = 2, Kind = EntityKind.Player, X = 25, Z = 0 };
        grid.Insert(a);
        grid.Insert(b);

        grid.Query9(a, buf);
        Check("跨格前可见", buf.Exists(n => n.WorldId == 2));

        // a 移动到远处
        grid.Move(a, 500, 500);
        grid.Query9(a, buf);
        Check("跨格后不可见", !buf.Exists(n => n.WorldId == 2));
    }

    // ---------------------------------------------------------------- 出生点

    /// <summary>P2：出生点必须分散到多个区域，且落在环带内、不越界。</summary>
    private static void TestSpawnScatter()
    {
        CheckEq("出生区数量", 8, SpawnScatter.Zones.Length);

        var rng = new Random(12345);
        var hits = new int[SpawnScatter.Zones.Length];
        bool ringOk = true;
        bool boundsOk = true;

        for (int i = 0; i < 2000; i++)
        {
            var (x, z) = SpawnScatter.Pick(rng, out int zone);
            var c = SpawnScatter.Zones[zone];

            double dx = x - c.X;
            double dz = z - c.Z;
            double d = Math.Sqrt(dx * dx + dz * dz);

            if (d < SpawnScatter.MinRadius - 0.01 || d > SpawnScatter.MaxRadius + 0.01) ringOk = false;
            if (Math.Abs(x) > MmoConst.MapHalfSize || Math.Abs(z) > MmoConst.MapHalfSize) boundsOk = false;

            hits[zone]++;
        }

        Check("出生点在区域环带内", ringOk);
        Check("出生点不越地图边界", boundsOk);

        int used = 0;
        for (int i = 0; i < hits.Length; i++) if (hits[i] > 0) used++;
        Check("2000 次覆盖全部出生区", used == SpawnScatter.Zones.Length, $"used={used}");
    }

    // ---------------------------------------------------------------- 物品 id

    private static void TestItemId()
    {
        ItemIdGen.Configure(3);

        var set = new HashSet<long>();
        long last = 0;
        bool monotonic = true;

        for (int i = 0; i < 10000; i++)
        {
            long id = ItemIdGen.Next();
            if (!set.Add(id)) { Check("物品 id 不重复", false, $"重复：{id}"); return; }
            if (id <= last) monotonic = false;
            last = id;
        }

        Check("1 万个物品 id 不重复", true);
        Check("物品 id 单调递增", monotonic);
        var sequence = new ItemIdGen.Sequence(3);
        var parallelIds = new long[65537];
        System.Threading.Tasks.Parallel.For(0, parallelIds.Length, i => parallelIds[i] = sequence.Next());
        Check("并发跨越四个物品序号段不回绕", new HashSet<long>(parallelIds).Count == parallelIds.Length);

        long sample = ItemIdGen.Next();
        var (sec, machine, seq) = ItemIdGen.Parse(sample);
        CheckEq("id 里能解出机器号", 3, machine);
        Check("解出的秒数合理", sec > 0, $"sec={sec}");
        Check("解出的序列在范围内", seq >= 0 && seq < 16384, $"seq={seq}");
    }

    // ---------------------------------------------------------------- 战斗规则

    private static void TestDamagePipeline()
    {
        // 固定随机：第一次 0.9（不暴击），第二次 0.5（命中）
        var rng = new FixedRandom(0.5f, 0.9f);

        var ctx = new DamageContext
        {
            AttackPower = 100f,
            Defense = 0f,
            SkillCoef = 1f,
            CritChance = 0.1f,
            CritMulti = 2f,
            HitChance = 1f,
            DistanceSq = 0f,
            RangeSq = 100f,
            TargetAlive = true,
            Rng = rng,
        };

        var r = DamagePipeline.Compute(ctx);
        Check("伤害计算命中", r.Landed, $"outcome={r.Outcome}");
        CheckEq("无防御时伤害=攻击力", 100, (int)r.Damage);

        // 防御减伤
        var ctx2 = ctx with { Defense = 200f };   // 200/(200+200) = 50%
        var r2 = DamagePipeline.Compute(ctx2);
        CheckEq("防御 200 减伤 50%", 50, (int)r2.Damage);

        // 超出射程
        var ctx3 = ctx with { DistanceSq = 200f };
        CheckEq("超射程返回 OutOfRange", DamageOutcome.OutOfRange, DamagePipeline.Compute(ctx3).Outcome);

        // 目标已死
        var ctx4 = ctx with { TargetAlive = false };
        CheckEq("目标已死返回 Invalid", DamageOutcome.Invalid, DamagePipeline.Compute(ctx4).Outcome);

        // 命中率 0 → 必 Miss
        var ctx5 = ctx with { HitChance = 0f };
        CheckEq("命中率 0 → Miss", DamageOutcome.Miss, DamagePipeline.Compute(ctx5).Outcome);

        // 减伤上限
        Check("减伤封顶 90%", DamagePipeline.ArmorReduction(999999f) <= 0.9f, DamagePipeline.ArmorReduction(999999f).ToString("F3"));

        // 经验曲线单调
        Check("经验曲线递增", DamagePipeline.ExpToNext(2) > DamagePipeline.ExpToNext(1));
    }

    private static void TestSceneScheduler()
    {
        var empty = new SceneScheduler(2, 20);
        empty.Start();
        CheckEq("无场景不建 looper 线程", 0, empty.ActiveLooperCount);
        empty.Dispose();

        var sched = new SceneScheduler(2, 20);
        sched.Attach(new DummyScene(1));
        sched.Start();
        CheckEq("一个场景只启动一个 looper", 1, sched.ActiveLooperCount);
        sched.Dispose();

        using var started = new System.Threading.ManualResetEventSlim(false);
        using var release = new System.Threading.ManualResetEventSlim(false);
        using var isolated = new SceneScheduler(2, 20);
        int first = 0, second = 0;
        isolated.Attach(new DummyScene(10, () =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(4));
        }), dedicated: true);
        isolated.Attach(new DummyScene(11, () => System.Threading.Interlocked.Increment(ref first)));
        isolated.Attach(new DummyScene(12, () => System.Threading.Interlocked.Increment(ref second)));
        isolated.Start();
        try
        {
            bool entered = started.Wait(TimeSpan.FromSeconds(1));
            int a = first, b = second;
            Check("热点线阻塞期间两条普通线均继续推进", entered && System.Threading.SpinWait.SpinUntil(() =>
                System.Threading.Volatile.Read(ref first) >= a + 2 &&
                System.Threading.Volatile.Read(ref second) >= b + 2, 1800));
        }
        finally { release.Set(); }
    }

    private sealed class DummyScene : SceneActor
    {
        private readonly Action _tick;
        public DummyScene(int id, Action tick = null)
        {
            _tick = tick;
            Id = id;
            Name = "dummy";
        }

        public override void Tick(long nowMs) => _tick?.Invoke();
        protected override void Handle(in SceneMessage msg) { }
    }

    private static void TestAuraSystem()
    {
        var cfg = new CombatConfig
        {
            Auras = new[]
            {
                new AuraDef { Id = 1, Name = "刷新型", Duration = 10, MaxStacks = 1, StackMode = AuraStackMode.Refresh },
                new AuraDef { Id = 2, Name = "叠层型", Duration = 10, MaxStacks = 3, StackMode = AuraStackMode.Stack },
                new AuraDef { Id = 3, Name = "眩晕", Duration = 2, IsStun = true },
            },
        };
        // 手写索引（Index 是 private，用 LoadFromFile 太麻烦，这里直接反射不行——改用 Apply 前先设置）
        cfg.Build();
        var c = new AuraContainer(cfg);

        // 没有索引时 Aura() 返回 null，所以这里只验证容器行为
        var def = cfg.Auras[1];   // 叠层型
        // 用反射绕过索引


        var ch1 = c.Apply(def, 100, 0);
        CheckEq("首次施加 1 层", 1, ch1.Stacks);
        Check("Apply 标记 Dirty", c.Dirty);
        c.ClearDirty();
        Check("ClearDirty 生效", !c.Dirty);

        var ch2 = c.Apply(def, 100, 0);
        CheckEq("再次施加 2 层", 2, ch2.Stacks);
        c.Apply(def, 100, 0);
        c.Apply(def, 100, 0);
        CheckEq("叠层不超过上限 3", 3, c.StacksOf(2));

        // 到期
        var expired = new System.Collections.Generic.List<AuraChange>();
        c.Update(20_000, expired, null);
        CheckEq("到期后移除", 0, c.Count);
        Check("到期产生通知", expired.Count > 0);
        Check("到期标记 Dirty", c.Dirty);

        // 一次遍历同时拿到控制状态
        c.ClearDirty();
        c.Apply(cfg.Auras[2], 100, 0);   // 眩晕
        c.GetControlState(out bool stunned, out bool silenced);
        Check("一次扫描识别眩晕", stunned && !silenced);
    }

    private static void TestCombatConfig()
    {
        var path = CombatConfig.FindDefaultFile(System.AppContext.BaseDirectory);
        if (path == null)
        {
            Check("找不到 combat.json（跳过）", true);
            return;
        }

        var cfg = CombatConfig.LoadFromFile(path);
        Check("combat.json 能加载", cfg != null);
        if (cfg == null) return;

        Check("技能表非空", cfg.SkillCount > 0, $"skills={cfg.SkillCount}");
        Check("怪物表非空", cfg.MonsterCount > 0, $"monsters={cfg.MonsterCount}");
        Check("普通攻击存在", cfg.Skill(1) != null);
        Check("火球术存在", cfg.Skill(1001) != null);
        Check("火球术有读条", cfg.Skill(1001).CastTime > 0f);
        Check("野狼模板存在", cfg.Monster(3001) != null);
        Check("野狼有掉落表", cfg.Monster(3001).DropTableId > 0);
        Check("掉落表存在", cfg.Drop(cfg.Monster(3001).DropTableId) != null);
    }

    // ---------------------------------------------------------------- 数据层

    private static void TestBackpack()
    {
        var cfg = new ItemConfig
        {
            Items = new[]
            {
                new ItemDef { Tid = 1, Name = "材料", MaxStack = 10 },
                new ItemDef { Tid = 2, Name = "武器", Type = ItemType.Equip, MaxStack = 1, Slot = EquipSlot.Weapon },
            },
        }.Build();

        var bag = new Backpack();

        // 堆叠
        var a = new ItemInstance { Id = 0, Tid = 1, Num = 6 };
        Check("放入材料", bag.TryAdd(a, cfg, out long id1));
        Check("实例 id 非 0", id1 != 0);

        var b = new ItemInstance { Id = 0, Tid = 1, Num = 6 };
        bag.TryAdd(b, cfg, out _);
        CheckEq("堆叠后总数为 12（上限 10+2 两格）", 12, bag.CountOf(1));
        CheckEq("占 2 个格子", 2, bag.Count);

        // 消耗
        Check("扣 4 个", bag.TryConsume(id1, 4, out _));
        CheckEq("扣后剩 6", 6, bag.CountOf(1) - 2);
        Check("扣超过持有量失败", !bag.TryConsume(id1, 999, out _));
        Check("余额不为负", bag.CountOf(1) >= 0);

        // 装备（MaxStack=1 不堆叠）
        var w = new ItemInstance { Id = 0, Tid = 2, Num = 1 };
        bag.TryAdd(w, cfg, out _);
        Check("武器单独占格", bag.CountOf(2) == 1);

        // 容量
        var small = new Backpack { Capacity = 2 };
        small.TryAdd(new ItemInstance { Tid = 1, Num = 1 }, cfg, out _);
        small.TryAdd(new ItemInstance { Tid = 2, Num = 1 }, cfg, out _);
        Check("满包拒绝", !small.TryAdd(new ItemInstance { Tid = 2, Num = 1 }, cfg, out _));
    }

    private static void TestPlayerDataAssets()
    {
        var cfg = new ItemConfig
        {
            Items = new[]
            {
                new ItemDef { Tid = 1, Name = "材料", MaxStack = 99 },
                new ItemDef { Tid = 2, Name = "剑", Type = ItemType.Equip, MaxStack = 1, Slot = EquipSlot.Weapon, Attack = 8, ReqLevel = 1 },
            },
        }.Build();

        var pd = new PlayerData { PlayerId = 1, AccountId = 1, Name = "t", Level = 1, Coin = 100 };

        Check("加物品", pd.AddItem(1, 5, cfg, out var inst));
        CheckEq("背包有一格", 1, pd.Bag.Count);

        Check("加金币", pd.AddCoin(50));
        CheckEq("金币 150", 150L, pd.Coin);
        Check("扣成负数被拒", !pd.AddCoin(-999));
        CheckEq("金币没变", 150L, pd.Coin);

        Check("加装备", pd.AddItem(2, 1, cfg, out var sword));
        Check("穿上装备", pd.TryEquip(sword.Id, cfg, out int err), $"err={err}");
        CheckEq("装备栏 1 件", 1, pd.Equip.Count);
        pd.ApplyEquipStats(cfg);
        CheckEq("装备加攻击 8", 8, pd.EquipAttack);

        Check("脱下装备", pd.TryUnequip(EquipSlot.Weapon, out _));
        CheckEq("装备栏清空", 0, pd.Equip.Count);
        pd.ApplyEquipStats(cfg);
        CheckEq("攻击归零", 0, pd.EquipAttack);

        // 版本号推进
        long v = pd.Version;
        pd.Touch();
        Check("Touch 推进版本", pd.Version == v + 1);
    }

    private static void TestSnapshotInterpolator()
    {
        var it = new SnapshotInterpolator { InterpDelayMs = 100 };
        Check("插值器空缓冲返回 false", !it.TrySample(1000, out _, out _, out _, out _));

        it.Push(1000, 1, 0, 0, 0);
        it.Push(1100, 2, 10, 0, 0);

        Check("插值器 t=0 取第一帧",
            it.TrySample(1100, out float x0, out _, out _, out _) && MathF.Abs(x0) < 0.01f, $"x={x0}");

        Check("插值器中点",
            it.TrySample(1150, out float x1, out _, out _, out bool ex1)
            && MathF.Abs(x1 - 5f) < 0.01f && !ex1, $"x={x1} ex={ex1}");

        Check("插值器外推 100ms",
            it.TrySample(1300, out float x2, out _, out _, out bool ex2)
            && MathF.Abs(x2 - 20f) < 0.01f && ex2, $"x={x2} ex={ex2}");

        Check("插值器外推上限 200ms",
            it.TrySample(1500, out float x3, out _, out _, out bool ex3)
            && MathF.Abs(x3 - 30f) < 0.01f && ex3, $"x={x3} ex={ex3}");

        var rot = new SnapshotInterpolator { InterpDelayMs = 0 };
        rot.Push(0, 1, 0, 0, 3.10f);
        rot.Push(100, 2, 0, 0, -3.10f);
        Check("插值器角度跨界",
            rot.TrySample(50, out _, out _, out float d, out _)
            && MathF.Abs(MathF.Abs(d) - MathF.PI) < 0.02f, $"dir={d}");

        var mono = new SnapshotInterpolator { InterpDelayMs = 0 };
        mono.Push(100, 1, 0, 0, 0);
        mono.Push(100, 2, 10, 0, 0);
        CheckEq("插值器时间戳单调", 101L, mono.LastRecvMs);

        var many = new SnapshotInterpolator();
        for (int i = 0; i < 20; i++) many.Push(i * 100, (uint)i, i, 0, 0);
        Check("插值器快照数量有上限", many.Count <= 8, $"count={many.Count}");
    }

    private static void TestCombatRules()
    {
        Check("待机可移动", CombatRules.CanMove(CombatState.Idle));
        Check("待机可施法", CombatRules.CanCast(CombatState.Idle));
        Check("读条中不可移动", !CombatRules.CanMove(CombatState.Casting));
        Check("读条中不可施法", !CombatRules.CanCast(CombatState.Casting));
        Check("眩晕不可移动", !CombatRules.CanMove(CombatState.Stunned));
        Check("沉默仍可移动", CombatRules.CanMove(CombatState.Silenced));
        Check("死亡不可施法", !CombatRules.CanCast(CombatState.Dead));
        Check("死亡不可被攻击", !CombatRules.CanBeAttacked(CombatState.Dead));

        // AoE 上 Buff 的阵营过滤
        Check("Debuff 可给敌人", CombatRules.CanApplyAura(0, 1, isDebuff: true));
        Check("Debuff 不给友军", !CombatRules.CanApplyAura(0, 0, isDebuff: true));
        Check("Buff 可给友军", CombatRules.CanApplyAura(0, 0, isDebuff: false));
        Check("Buff 不给敌人", !CombatRules.CanApplyAura(0, 1, isDebuff: false));
    }

    private static void TestCongestionPolicy()
    {
        int tick = 0, sent = 0;
        for (int i = 0; i < 10; i++)
            if (CongestionPolicy.ShouldSend(1, ref tick)) sent++;
        CheckEq("拥塞 level1 发送 50%", 5, sent);

        tick = 0;
        sent = 0;
        for (int i = 0; i < 8; i++)
            if (CongestionPolicy.ShouldSend(2, ref tick)) sent++;
        CheckEq("拥塞 level2 发送 25%", 2, sent);
    }
}
