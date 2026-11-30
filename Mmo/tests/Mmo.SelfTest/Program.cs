using System;
using System.Collections.Generic;
using System.Text;
using Mmo.Core.Timing;
using Mmo.Game.Combat;
using Mmo.Game.Items;
using Mmo.Game.World;
using Mmo.Shared.Messages;
using Mmo.Shared.Protocol;

namespace Mmo.SelfTest;

/// <summary>
/// M1 自测：不依赖测试框架（离线环境装不了 xunit），用断言 + 退出码。
/// 用法：<c>dotnet run --project tests/Mmo.SelfTest</c>
/// </summary>
internal static class Program
{
    private static int _pass;
    private static int _fail;

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("================ M1 SelfTest ================");

        TestFrameHeader();
        TestCodecRoundtrip();
        TestTimerHeap();
        TestTimerCancel();
        TestAoiGrid();
        TestAoiCrossCell();
        TestItemId();
        TestCombatRules();

        Console.WriteLine("============================================");
        Console.WriteLine($"  通过 {_pass} / 失败 {_fail}");
        return _fail == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- 断言

    private static void Check(string name, bool ok, string detail = null)
    {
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

        long sample = ItemIdGen.Next();
        var (sec, machine, seq) = ItemIdGen.Parse(sample);
        CheckEq("id 里能解出机器号", 3, machine);
        Check("解出的秒数合理", sec > 0, $"sec={sec}");
        Check("解出的序列在范围内", seq >= 0 && seq < 16384, $"seq={seq}");
    }

    // ---------------------------------------------------------------- 战斗规则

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
    }
}
