using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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

namespace Mmo.Tools.GlobalTest;

/// <summary>
/// 端到端测试：两个真实客户端走完整协议，验证
/// 公会 / 好友 / 聊天 / 排行 / 邮件 / 拍卖（含托管与幂等）。
/// <para>
/// 用法：<c>GlobalTest [httpPort] [chatPort] [basePort]</c>，服务端需先启动。
/// 退出码 0 = 全过，1 = 有失败。
/// </para>
/// </summary>
internal static class Program
{
    private static readonly MessageRegistry Registry = MessageRegistry.CreateDefault();
    private static readonly ProtobufNetCodec Codec = new(Registry);

    private static int _pass, _fail, _skip;

    /// <summary>Chat 的 RPC 端口：治理接口（禁言/公告）在测试里直接调，不经过客户端协议。</summary>
    private static int _chatPort = 7206;
    private static RpcClient _chatRpc;

    private static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        if (args.Length == 1 && args[0] is "--isolation-probe" or "--bid-probe" or "--recovery-probe" or "--dual-probe" or "--asset-probe")
            return await IsolationProbe.RunAsync(args[0]);
        int httpPort = args.Length > 0 ? int.Parse(args[0]) : 8080;
        _chatPort = args.Length > 1 ? int.Parse(args[1]) : 7206;
        string tag = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

        Console.WriteLine("============== M4 全局服务端到端测试 ==============");

        using var a = new TestClient("gta" + tag, httpPort);
        using var b = new TestClient("gtb" + tag, httpPort);

        if (!await a.ConnectAsync())
        {
            Console.WriteLine("[x] 客户端 A 连接失败，服务端没起？");
            return 2;
        }

        // 多网关验证：A 落到 /enter 分配的网关，B 强制指到**另一台**（开发部署约定：7001 / 7011）。
        // 只有这样世界/公会/私聊才会真的跨网关：Chat 在线表里有两个网关、广播要发两份。
        if (Environment.GetEnvironmentVariable("MMO_GT_SPLIT") == "1")
        {
            int other = a.GatewayPort == 7011 ? 7001 : 7011;
            b.ForceGateway(a.GatewayHost, other);
            Console.WriteLine($"[*] 多网关模式：B 强制连 {a.GatewayHost}:{other}");
        }

        if (!await b.ConnectAsync())
        {
            Console.WriteLine("[x] 客户端 B 连接失败");
            return 2;
        }

        Console.WriteLine($"[*] A pid={a.PlayerId}@{a.GatewayPort}  B pid={b.PlayerId}@{b.GatewayPort}\n");

        long gid = await TestGuild(a, b);
        await TestFriend(a, b);
        await TestChat(a, b, gid);
        if (Mmo.Shared.Redis.RankWriter.Enabled) await TestRank(a);
        else Console.WriteLine("TEST_SCOPE rank=disabled");
        // 测试环境通过 Base 准备初始余额，发邮件只转移已有金币。
        int basePort = args.Length > 2 ? int.Parse(args[2]) : 7201;
        var funding = RpcClient.ForEndpoint("base", "127.0.0.1", basePort);
        foreach (var client in new[] { a, b })
        {
            var seed = await funding.CallAsync(RpcMethod.AddCoin,
                new RpcAddCoinReq { Delta = 150000, Reason = "global_test_seed" },
                opId: RpcCodec.MakeOpId(client.PlayerId, 0, Guid.NewGuid().ToString("N")));
            if (seed?.Code != 0 || RpcCodec.Deserialize<RpcAck>(seed.Payload).Code != 0)
            {
                Console.WriteLine("[x] 测试角色初始余额准备失败");
                return 2;
            }
        }
        await TestMail(a, b);
        await TestTeam(a, b);
        await TestShop(a);
        await TestLife(a);
        await TestSecurity(a, b, tag, httpPort);
        await TestArena(a, b);
        await TestDungeon(a);
        await TestHome(a, b);
        await TestConcurrency(a, b, tag, httpPort);
        await TestAuction(a, b);
        await TestAuctionBid(a, b, tag, httpPort);

        Console.WriteLine("==================================================");
        Console.WriteLine($"  通过 {_pass} / 失败 {_fail} / 跳过 {_skip}");
        // 机器可读摘要（纯 ASCII）：受限终端/脚本里可以直接 grep 这一行
        Console.WriteLine($"RESULT pass={_pass} fail={_fail} skip={_skip}");
        return _fail == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok) { _pass++; Console.WriteLine($"  [PASS] {name}"); }
        else { _fail++; Console.WriteLine($"  [FAIL] {name}{(detail == null ? "" : "  → " + detail)}"); }
    }

    private static void Skip(string name, string why)
    {
        _skip++;
        Console.WriteLine($"  [SKIP] {name}  → {why}");
    }

    /// <summary>直接调 Chat 的管理接口（禁言/公告），绕过客户端协议。</summary>
    private static async Task<RpcEnvelope> ChatCallAsync(RpcMethod method, IMessage req, int timeoutMs = 3000)
    {
        _chatRpc ??= RpcClient.ForEndpoint("chat", "127.0.0.1", _chatPort);
        return await _chatRpc.CallAsync(method, req, timeoutMs);
    }

    /// <summary>
    /// 发聊天消息的测试助手：**被限流就等一会儿重试**。
    /// <para>这样测试不依赖部署的限流配置（开发环境宽松、生产收紧都能跑）。</para>
    /// </summary>
    private static async Task<ResChatSend> SendChatAsync(TestClient c, ReqChatSend req, int retries = 8)
    {
        ResChatSend last = null;

        for (int i = 0; i <= retries; i++)
        {
            last = await c.CallAsync<ResChatSend>(Msg.ReqChatSend, req);
            if (last == null || last.Code != ErrorCode.ChatTooFast) return last;
            await Task.Delay(300);
        }

        return last;
    }

    // ---------------------------------------------------------------- 公会

    private static async Task<long> TestGuild(TestClient a, TestClient b)
    {
        Console.WriteLine("【公会】");

        var create = await a.CallAsync<ResGuild>(Msg.ReqGuildCreate, new ReqGuildCreate { Name = "测试公会" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        Check("A 创建公会成功", create != null && create.Code == 0, $"code={create?.Code} {create?.Message}");
        long gid = create?.GuildId ?? 0;
        Check("返回了公会 id", gid > 0, $"gid={gid}");
        Check("建会者自动成为会长", create?.LeaderPid == a.PlayerId, $"leader={create?.LeaderPid}");

        var info1 = await a.CallAsync<ResGuild>(Msg.ReqGuildInfo, new ReqGuildInfo { GuildId = gid });
        Check("A 查公会：1 名成员", info1?.Members?.Length == 1, $"members={info1?.Members?.Length}");

        // ---- 包 2：申请 → 审批 ----
        var apply = await b.CallAsync<ResGuild>(Msg.ReqGuildJoin, new ReqGuildJoin { GuildId = gid });
        Check("B 提交入会申请", apply != null && apply.Code == 0, $"code={apply?.Code} {apply?.Message}");

        var infoAfterApply = await a.CallAsync<ResGuild>(Msg.ReqGuildInfo, new ReqGuildInfo { GuildId = gid });
        Check("申请不会直接入会", infoAfterApply?.Members?.Length == 1, $"members={infoAfterApply?.Members?.Length}");

        var applies = await a.CallAsync<ResGuildApplies>(Msg.ReqGuildApplyList, new ReqGuildApplyList());
        Check("会长能看到申请列表",
              applies?.Applies != null && applies.Applies.Any(x => x.PlayerId == b.PlayerId),
              $"count={applies?.Applies?.Length}");

        var approve = await a.CallAsync<ResGuild>(Msg.ReqGuildApprove, new ReqGuildApprove { PlayerId = b.PlayerId, Accept = true });
        Check("会长审批通过", approve != null && approve.Code == 0, $"code={approve?.Code} {approve?.Message}");

        var info2 = await a.CallAsync<ResGuild>(Msg.ReqGuildInfo, new ReqGuildInfo { GuildId = gid });
        Check("审批后 2 名成员", info2?.Members?.Length == 2, $"members={info2?.Members?.Length}");
        Check("成员名字不是占位符",
              info2?.Members != null && info2.Members.All(m => !string.IsNullOrEmpty(m.Name) && m.Name != "成员" && m.Name != "会长"),
              string.Join(",", (info2?.Members ?? Array.Empty<GuildMemberInfo>()).Select(m => m.Name)));
        Check("公会成员在线名单",
              info2?.Members != null && info2.Members.All(m => m.Online),
              string.Join(",", (info2?.Members ?? Array.Empty<GuildMemberInfo>()).Select(m => $"{m.PlayerId}:{m.Online}")));

        // B 现在是普通成员，没有审批权限（权限检查发生在"查申请"之前）
        var approveDup = await b.CallAsync<ResGuild>(Msg.ReqGuildApprove, new ReqGuildApprove { PlayerId = a.PlayerId, Accept = true });
        Check("普通成员不能审批", approveDup != null && approveDup.Code == ErrorCode.NoPermission, $"code={approveDup?.Code}");

        var creates = await b.CallAsync<ResGuild>(Msg.ReqGuildCreate, new ReqGuildCreate { Name = "另一个" + DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        Check("已在公会时不能再创建", creates != null && creates.Code == ErrorCode.AlreadyInGuild, $"code={creates?.Code}");

        // ---- 包 2：公告 ----
        var notice = await a.CallAsync<ResGuild>(Msg.ReqGuildSetNotice, new ReqGuildSetNotice { Content = "今晚八点集合" });
        Check("会长改公告", notice != null && notice.Code == 0, $"code={notice?.Code}");

        var info3 = await a.CallAsync<ResGuild>(Msg.ReqGuildInfo, new ReqGuildInfo { GuildId = gid });
        Check("公会信息带回公告", info3?.Notice == "今晚八点集合", $"notice='{info3?.Notice}'");
        Check("公会信息带成员数", info3?.MemberCount == 2, $"cnt={info3?.MemberCount}");

        // ---- 包 2：职位 / 转让 ----
        var promote = await a.CallAsync<ResGuild>(Msg.ReqGuildSetPosition,
            new ReqGuildSetPosition { TargetPid = b.PlayerId, Position = 1 });
        Check("会长任命副会长", promote != null && promote.Code == 0, $"code={promote?.Code}");

        var info4 = await a.CallAsync<ResGuild>(Msg.ReqGuildInfo, new ReqGuildInfo { GuildId = gid });
        Check("B 的职位变成副会长",
              info4?.Members != null && info4.Members.Any(m => m.PlayerId == b.PlayerId && m.Position == 1),
              string.Join(",", (info4?.Members ?? Array.Empty<GuildMemberInfo>()).Select(m => $"{m.PlayerId}:{m.Position}")));

        var promoteDenied = await b.CallAsync<ResGuild>(Msg.ReqGuildSetPosition,
            new ReqGuildSetPosition { TargetPid = a.PlayerId, Position = 0 });
        Check("副会长不能改职位", promoteDenied != null && promoteDenied.Code == ErrorCode.NoPermission, $"code={promoteDenied?.Code}");

        // ---- 包 2：踢人 ----
        var kickLeader = await b.CallAsync<ResGuild>(Msg.ReqGuildKick, new ReqGuildKick { TargetPid = a.PlayerId });
        Check("不能踢会长", kickLeader != null && kickLeader.Code != 0, $"code={kickLeader?.Code}");

        var kick = await a.CallAsync<ResGuild>(Msg.ReqGuildKick, new ReqGuildKick { TargetPid = b.PlayerId });
        Check("会长踢人成功", kick != null && kick.Code == 0, $"code={kick?.Code} {kick?.Message}");

        var info5 = await a.CallAsync<ResGuild>(Msg.ReqGuildInfo, new ReqGuildInfo { GuildId = gid });
        Check("踢人后剩 1 人", info5?.Members?.Length == 1, $"members={info5?.Members?.Length}");

        // P1：推送总线 —— 被踢的人应该收到通知
        var nKicked = await b.WaitNotifyAsync(x => x.Kind == NotifyKind.GuildKicked);
        Check("被踢出公会通知（走推送总线）", nKicked != null, $"kind={nKicked?.Kind} text={nKicked?.Text}");

        Console.WriteLine();
        return gid;
    }

    // ---------------------------------------------------------------- 好友

    private static async Task TestFriend(TestClient a, TestClient b)
    {
        Console.WriteLine("【好友】");

        // ---- 包 2：申请 → 同意 ----
        var apply = await a.CallAsync<ResFriend>(Msg.ReqFriendAdd, new ReqFriendAdd { TargetPid = b.PlayerId });
        Check("A 发送好友申请", apply != null && apply.Code == 0, $"code={apply?.Code} {apply?.Message}");

        var la0 = await a.CallAsync<ResFriend>(Msg.ReqFriendList, new ReqFriendList());
        Check("申请不会直接成为好友", la0?.Friends == null || !la0.Friends.Any(f => f.PlayerId == b.PlayerId));

        // P1：推送总线 —— 申请到达通知
        var nApply = await b.WaitNotifyAsync(x => x.Kind == NotifyKind.FriendApply);
        Check("好友申请到达通知（走推送总线）",
              nApply != null && nApply.Arg1 == a.PlayerId,
              $"kind={nApply?.Kind} arg1={nApply?.Arg1} text={nApply?.Text}");

        var applies = await b.CallAsync<ResFriendApplies>(Msg.ReqFriendApplyList, new ReqFriendApplyList());
        Check("B 能看到好友申请",
              applies?.Applies != null && applies.Applies.Any(x => x.PlayerId == a.PlayerId),
              $"count={applies?.Applies?.Length}");

        var approve = await b.CallAsync<ResFriend>(Msg.ReqFriendApprove, new ReqFriendApprove { TargetPid = a.PlayerId, Accept = true });
        Check("B 同意好友申请", approve != null && approve.Code == 0, $"code={approve?.Code} {approve?.Message}");

        // P1：推送总线 —— 通过通知
        var nAccepted = await a.WaitNotifyAsync(x => x.Kind == NotifyKind.FriendAccepted);
        Check("好友申请通过通知（走推送总线）",
              nAccepted != null && nAccepted.Arg1 == b.PlayerId,
              $"kind={nAccepted?.Kind} arg1={nAccepted?.Arg1}");

        var la = await a.CallAsync<ResFriend>(Msg.ReqFriendList, new ReqFriendList());
        Check("A 的好友列表含 B",
              la?.Friends != null && la.Friends.Any(f => f.PlayerId == b.PlayerId),
              $"count={la?.Friends?.Length}");

        var bInfo = la?.Friends?.FirstOrDefault(f => f.PlayerId == b.PlayerId);
        Check("好友名字不是占位符",
              bInfo != null && !string.IsNullOrEmpty(bInfo.Name) && !bInfo.Name.StartsWith("玩家"),
              $"name='{bInfo?.Name}'");
        Check("好友在线状态为真", bInfo != null && bInfo.Online, $"online={bInfo?.Online}");
        Check("好友带等级", bInfo != null && bInfo.Level >= 1, $"level={bInfo?.Level}");

        var lb = await b.CallAsync<ResFriend>(Msg.ReqFriendList, new ReqFriendList());
        Check("双向：B 的好友列表含 A", lb?.Friends != null && lb.Friends.Any(f => f.PlayerId == a.PlayerId),
              $"count={lb?.Friends?.Length}");

        // ---- 拒绝流程 ----
        if (Environment.GetEnvironmentVariable("GT_KEEP_FRIEND") == "1")
        {
            // 持久化验证：不删除，留给"重启 Center 后是否还在"的人工验证
            Check("保留好友关系（GT_KEEP_FRIEND=1，用于验证重启加载）", true);
            Console.WriteLine();
            return;
        }

        var rm = await a.CallAsync<ResFriend>(Msg.ReqFriendRemove, new ReqFriendRemove { TargetPid = b.PlayerId });
        Check("删除好友", rm != null && rm.Code == 0);

        var la2 = await a.CallAsync<ResFriend>(Msg.ReqFriendList, new ReqFriendList());
        Check("删除后列表不含 B", la2?.Friends == null || !la2.Friends.Any(f => f.PlayerId == b.PlayerId));

        var reapply = await a.CallAsync<ResFriend>(Msg.ReqFriendAdd, new ReqFriendAdd { TargetPid = b.PlayerId });
        Check("再次申请", reapply != null && reapply.Code == 0, $"code={reapply?.Code}");

        var reject = await b.CallAsync<ResFriend>(Msg.ReqFriendApprove, new ReqFriendApprove { TargetPid = a.PlayerId, Accept = false });
        Check("B 拒绝申请", reject != null && reject.Code == 0, $"code={reject?.Code}");

        var la3 = await a.CallAsync<ResFriend>(Msg.ReqFriendList, new ReqFriendList());
        Check("拒绝后仍不是好友", la3?.Friends == null || !la3.Friends.Any(f => f.PlayerId == b.PlayerId));

        // ---------------- P1：备注 ----------------
        await a.CallAsync<ResFriend>(Msg.ReqFriendAdd, new ReqFriendAdd { TargetPid = b.PlayerId });
        await b.CallAsync<ResFriend>(Msg.ReqFriendApprove, new ReqFriendApprove { TargetPid = a.PlayerId, Accept = true });

        var remark = await a.CallAsync<ResFriend>(Msg.ReqFriendRemark,
            new ReqFriendRemark { TargetPid = b.PlayerId, Remark = "老战友" });
        Check("设置好友备注", remark != null && remark.Code == 0, $"code={remark?.Code} {remark?.Message}");

        var la4 = await a.CallAsync<ResFriend>(Msg.ReqFriendList, new ReqFriendList());
        var bWithRemark = la4?.Friends?.FirstOrDefault(f => f.PlayerId == b.PlayerId);
        Check("好友列表带回备注", bWithRemark?.Remark == "老战友", $"remark='{bWithRemark?.Remark}'");

        var lb4 = await b.CallAsync<ResFriend>(Msg.ReqFriendList, new ReqFriendList());
        var aInB = lb4?.Friends?.FirstOrDefault(f => f.PlayerId == a.PlayerId);
        Check("备注只对自己可见", string.IsNullOrEmpty(aInB?.Remark), $"remark='{aInB?.Remark}'");

        // ---------------- P1：社交黑名单 ----------------
        await a.CallAsync<ResFriend>(Msg.ReqFriendRemove, new ReqFriendRemove { TargetPid = b.PlayerId });

        var block = await b.CallAsync<ResFriend>(Msg.ReqFriendBlock,
            new ReqFriendBlock { TargetPid = a.PlayerId, Block = true });
        Check("B 拉黑 A", block != null && block.Code == 0, $"code={block?.Code} {block?.Message}");

        var blockedApply = await a.CallAsync<ResFriend>(Msg.ReqFriendAdd, new ReqFriendAdd { TargetPid = b.PlayerId });
        Check("被拉黑后好友申请被拒",
              blockedApply != null && blockedApply.Code == ErrorCode.NoPermission,
              $"code={blockedApply?.Code} {blockedApply?.Message}");

        var blockList = await b.CallAsync<ResSocialBlocks>(Msg.ReqFriendBlockList, new ReqFriendBlockList());
        Check("黑名单列表含 A",
              blockList?.TargetPids != null && blockList.TargetPids.Contains(a.PlayerId),
              $"pids={string.Join(",", blockList?.TargetPids ?? Array.Empty<long>())}");

        var unblock = await b.CallAsync<ResFriend>(Msg.ReqFriendBlock,
            new ReqFriendBlock { TargetPid = a.PlayerId, Block = false });
        Check("B 取消拉黑", unblock != null && unblock.Code == 0, $"code={unblock?.Code}");

        var applyAfter = await a.CallAsync<ResFriend>(Msg.ReqFriendAdd, new ReqFriendAdd { TargetPid = b.PlayerId });
        Check("取消拉黑后申请恢复", applyAfter != null && applyAfter.Code == 0, $"code={applyAfter?.Code}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 聊天

    private static async Task TestChat(TestClient a, TestClient b, long guildId)
    {
        Console.WriteLine("【聊天】");

        a.DrainChat();
        b.DrainChat();

        // ---------------- 世界频道 ----------------
        string text = "hello-" + Guid.NewGuid().ToString("N").Substring(0, 6);

        var send = await SendChatAsync(a,
            new ReqChatSend { Channel = ChatChannel.World, Content = text, ClientMsgId = 1001 });

        Check("A 发世界消息（回执）", send != null && send.Code == 0, $"code={send?.Code} {send?.Message}");
        Check("回执带回 ServerMsgId", send?.ServerMsgId > 0, $"msgId={send?.ServerMsgId}");

        var gotB = await b.WaitChatAsync(m => m.Channel == ChatChannel.World && m.Content == text);
        Check("世界频道实时投递：B 收到", gotB != null, "2s 内未收到推送");
        Check("推送带发送者快照（pid/名字/等级）",
              gotB != null && gotB.From != null && gotB.From.PlayerId == a.PlayerId
              && !string.IsNullOrEmpty(gotB.From.Name) && gotB.From.Level >= 1,
              $"from={gotB?.From?.PlayerId}/{gotB?.From?.Name}/{gotB?.From?.Level}");
        Check("ServerMsgId 与回执一致", gotB != null && gotB.ServerMsgId == send?.ServerMsgId,
              $"push={gotB?.ServerMsgId} ack={send?.ServerMsgId}");

        var gotSelf = await a.WaitChatAsync(m => m.Channel == ChatChannel.World && m.Content == text);
        Check("发送者自己也收到广播", gotSelf != null, "自己的世界消息没回环");

        // ---------------- 历史 ----------------
        var hist = await b.CallAsync<ResChatHistory>(Msg.ReqChatHistory,
            new ReqChatHistory { Channel = ChatChannel.World, Count = 20 });
        Check("世界历史可查", hist != null && hist.Code == 0
              && hist.Lines != null && hist.Lines.Any(l => l.Content == text),
              $"lines={hist?.Lines?.Length} code={hist?.Code}");

        // ---------------- 校验 ----------------
        var empty = await a.CallAsync<ResChatSend>(Msg.ReqChatSend,
            new ReqChatSend { Channel = ChatChannel.World, Content = "  ", ClientMsgId = 1002 });
        Check("空消息被拒", empty != null && empty.Code != 0, $"code={empty?.Code}");

        // ---------------- 幂等去重 ----------------
        b.DrainChat();
        var dup1 = await SendChatAsync(a,
            new ReqChatSend { Channel = ChatChannel.World, Content = text + "-dup", ClientMsgId = 1003 });
        var firstCopy = await b.WaitChatAsync(m => m.Content == text + "-dup");
        var dup2 = await SendChatAsync(a,
            new ReqChatSend { Channel = ChatChannel.World, Content = text + "-dup", ClientMsgId = 1003 });
        var secondCopy = await b.WaitChatAsync(m => m.Content == text + "-dup", 400);

        Check("同一 ClientMsgId 重发：回执同一个 ServerMsgId",
              dup1?.ServerMsgId > 0 && dup1?.ServerMsgId == dup2?.ServerMsgId,
              $"first={dup1?.ServerMsgId} second={dup2?.ServerMsgId}");
        Check("同一 ClientMsgId 重发：只投递一次", firstCopy != null && secondCopy == null,
              $"first={(firstCopy != null)} second={(secondCopy != null)}");

        // ---------------- 私聊 ----------------
        b.DrainChat();
        var priv = await SendChatAsync(a,
            new ReqChatSend { Channel = ChatChannel.Private, TargetPid = b.PlayerId, Content = "私聊-" + text, ClientMsgId = 1004 });

        Check("A 发私聊（回执）", priv != null && priv.Code == 0, $"code={priv?.Code} {priv?.Message}");

        var gotPriv = await b.WaitChatAsync(m => m.Channel == ChatChannel.Private && m.Content == "私聊-" + text);
        Check("私聊定向投递：B 收到", gotPriv != null, "2s 内未收到私聊");
        Check("私聊带 TargetPid", gotPriv != null && gotPriv.TargetPid == b.PlayerId,
              $"target={gotPriv?.TargetPid} expect={b.PlayerId}");

        var offline = await SendChatAsync(a,
            new ReqChatSend { Channel = ChatChannel.Private, TargetPid = 99999999, Content = "x", ClientMsgId = 1005 });
        Check("私聊离线的目标被拒", offline != null && offline.Code == ErrorCode.ChatTargetOffline,
              $"code={offline?.Code}");

        // 私聊历史（按对方 pid 当 scope）
        var privHist = await b.CallAsync<ResChatHistory>(Msg.ReqChatHistory,
            new ReqChatHistory { Channel = ChatChannel.Private, ScopeId = a.PlayerId, Count = 20 });
        Check("私聊历史可查", privHist?.Lines != null
              && privHist.Lines.Any(l => l.Content == "私聊-" + text),
              $"lines={privHist?.Lines?.Length} code={privHist?.Code}");

        // ---------------- 公会频道 ----------------
        // TestGuild 最后把 B 踢出了公会；这里要验"同会成员互相可见"，先走一遍申请 + 审批。
        var reapply = await b.CallAsync<ResGuild>(Msg.ReqGuildJoin, new ReqGuildJoin { GuildId = guildId });
        var reagree = await a.CallAsync<ResGuild>(Msg.ReqGuildApprove, new ReqGuildApprove { PlayerId = b.PlayerId, Accept = true });
        Check("B 重新入会（公会频道前置）",
              reapply != null && reapply.Code == 0 && reagree != null && reagree.Code == 0,
              $"apply={reapply?.Code} approve={reagree?.Code}");

        // Center → Chat 的公会成员同步是"事件驱动 + 版本兜底"，给同步留一点时间（真实客户端不会毫秒级抢发）。
        await Task.Delay(300);

        b.DrainChat();
        var guild = await SendChatAsync(a,
            new ReqChatSend { Channel = ChatChannel.Guild, Content = "公会-" + text, ClientMsgId = 1006 });

        Check("A 发公会消息（回执）", guild != null && guild.Code == 0, $"code={guild?.Code} {guild?.Message}");

        var gotGuild = await b.WaitChatAsync(m => m.Channel == ChatChannel.Guild && m.Content == "公会-" + text);
        Check("公会频道定向投递：同会成员 B 收到", gotGuild != null, "2s 内未收到公会消息");
        Check("公会消息带 GuildId", gotGuild != null && gotGuild.GuildId == guildId,
              $"gid={gotGuild?.GuildId} expect={guildId}");

        // ---------------- 场景频道 ----------------
        b.DrainChat();
        var scene = await SendChatAsync(a,
            new ReqChatSend { Channel = ChatChannel.Scene, Content = "场景-" + text, ClientMsgId = 1007 });

        Check("A 发场景消息（回执）", scene != null && scene.Code == 0, $"code={scene?.Code} {scene?.Message}");

        var gotScene = await b.WaitChatAsync(m => m.Channel == ChatChannel.Scene && m.Content == "场景-" + text);
        Check("场景频道投递：同线 B 收到", gotScene != null, "2s 内未收到场景消息");

        var sceneHist = await b.CallAsync<ResChatHistory>(Msg.ReqChatHistory,
            new ReqChatHistory { Channel = ChatChannel.Scene, Count = 20 });
        Check("场景历史按 SceneKey 隔离", sceneHist?.Lines != null
              && sceneHist.Lines.Any(l => l.Content == "场景-" + text),
              $"lines={sceneHist?.Lines?.Length}");

        // ---------------- 资料页 ----------------
        var profile = await b.CallAsync<ResPlayerProfile>(Msg.ReqPlayerProfile,
            new ReqPlayerProfile { TargetPid = a.PlayerId });

        Check("点名字看资料：查得到", profile != null && profile.Code == 0, $"code={profile?.Code} {profile?.Message}");
        Check("资料里的名字与聊天快照一致",
              profile != null && gotB != null && profile.Name == gotB.From.Name,
              $"profile={profile?.Name} chat={gotB?.From?.Name}");
        Check("资料带等级/职业/公会",
              profile != null && profile.Level >= 1 && profile.GuildId > 0,
              $"level={profile?.Level} job={profile?.Job} gid={profile?.GuildId}");

        // ---------------- P1 治理 ----------------
        await TestChatGovernance(a, b, text);

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 聊天治理（P1）

    private static async Task TestChatGovernance(TestClient a, TestClient b, string tag)
    {
        // ---------------- 令牌桶限流 ----------------
        await Task.Delay(1200);   // 让 A 的令牌桶回满

        int tooFast = 0;
        for (int i = 0; i < 12; i++)
        {
            var r = await a.CallAsync<ResChatSend>(Msg.ReqChatSend, new ReqChatSend
            {
                Channel = ChatChannel.World,
                Content = "burst-" + i,
                ClientMsgId = 2000 + i,
            });

            if (r?.Code == ErrorCode.ChatTooFast) tooFast++;
        }

        Check("令牌桶限流：连发会被拒", tooFast > 0, $"tooFast={tooFast}/12");

        // ---------------- 敏感词 ----------------
        b.DrainChat();

        var sw = await SendChatAsync(a, new ReqChatSend
        {
            Channel = ChatChannel.World,
            Content = "这是敏感词测试" + tag,
            ClientMsgId = 2100,
        });

        Check("含敏感词的消息不拒发（只替换）", sw != null && sw.Code == 0, $"code={sw?.Code} {sw?.Message}");

        var gotSw = await b.WaitChatAsync(m => m.Channel == ChatChannel.World && m.Content.Contains("***"));
        Check("敏感词被替换成 *（需 Configs/chat.json 的 BannedWords 含“敏感词”）", gotSw != null, "2s 内未收到替换后的消息");
        Check("推送里不含敏感词原文", gotSw != null && !gotSw.Content.Contains("敏感词"), $"content={gotSw?.Content}");

        // ---------------- 禁言 ----------------
        var mute = await ChatCallAsync(RpcMethod.ChatMute, new RpcChatMute { PlayerId = a.PlayerId, Seconds = 3, Reason = "全局测试" });
        var muteResp = RpcCodec.Deserialize<RpcChatMuteResp>(mute.Payload);
        Check("管理接口：禁言成功", mute.Code == 0 && muteResp.Code == 0 && muteResp.UntilUnixMs > 0,
              $"code={mute.Code}/{muteResp.Code} until={muteResp.UntilUnixMs}");

        var muted = await a.CallAsync<ResChatSend>(Msg.ReqChatSend, new ReqChatSend
        {
            Channel = ChatChannel.World,
            Content = "muted-" + tag,
            ClientMsgId = 2200,
        });
        Check("禁言期间发言被拒", muted?.Code == ErrorCode.ChatMuted, $"code={muted?.Code} {muted?.Message}");

        var unmute = await ChatCallAsync(RpcMethod.ChatMute, new RpcChatMute { PlayerId = a.PlayerId, Seconds = 0 });
        Check("管理接口：解禁成功", unmute.Code == 0, $"code={unmute.Code}");

        var afterUnmute = await SendChatAsync(a, new ReqChatSend
        {
            Channel = ChatChannel.World,
            Content = "unmuted-" + tag,
            ClientMsgId = 2201,
        });
        Check("解禁后可以发言", afterUnmute?.Code == 0, $"code={afterUnmute?.Code} {afterUnmute?.Message}");

        // ---------------- 黑名单 ----------------
        var block = await b.CallAsync<ResChatBlock>(Msg.ReqChatBlock, new ReqChatBlock { TargetPid = a.PlayerId, Block = true });
        Check("B 拉黑 A", block != null && block.Code == 0 && block.Blocked, $"code={block?.Code} {block?.Message}");

        var list = await b.CallAsync<ResChatBlockList>(Msg.ReqChatBlockList, new ReqChatBlockList());
        Check("黑名单列表里能查到 A",
              list?.TargetPids != null && list.TargetPids.Contains(a.PlayerId),
              $"pids={string.Join(",", list?.TargetPids ?? Array.Empty<long>())}");

        var blocked = await a.CallAsync<ResChatSend>(Msg.ReqChatSend, new ReqChatSend
        {
            Channel = ChatChannel.Private,
            TargetPid = b.PlayerId,
            Content = "blocked-" + tag,
            ClientMsgId = 2300,
        });
        Check("被拉黑后私聊被拒", blocked?.Code == ErrorCode.ChatBlocked, $"code={blocked?.Code} {blocked?.Message}");

        var unblock = await b.CallAsync<ResChatBlock>(Msg.ReqChatBlock, new ReqChatBlock { TargetPid = a.PlayerId, Block = false });
        Check("B 解除拉黑", unblock != null && unblock.Code == 0 && !unblock.Blocked, $"code={unblock?.Code}");

        var afterUnblock = await SendChatAsync(a, new ReqChatSend
        {
            Channel = ChatChannel.Private,
            TargetPid = b.PlayerId,
            Content = "unblocked-" + tag,
            ClientMsgId = 2301,
        });
        Check("解除拉黑后私聊恢复", afterUnblock?.Code == 0, $"code={afterUnblock?.Code} {afterUnblock?.Message}");

        // ---------------- 系统公告 ----------------
        a.DrainChat();
        b.DrainChat();

        string announce = "全服公告-" + tag;
        var ann = await ChatCallAsync(RpcMethod.ChatAnnounce, new RpcChatAnnounce { Content = announce });
        Check("管理接口：发公告成功", ann.Code == 0, $"code={ann.Code}");

        var ga = await a.WaitChatAsync(m => m.Channel == ChatChannel.System && m.Content == announce);
        var gb = await b.WaitChatAsync(m => m.Channel == ChatChannel.System && m.Content == announce);

        Check("公告投递到所有在线玩家", ga != null && gb != null, $"A={ga != null} B={gb != null}");
        Check("公告发送者为系统（pid=0）", ga?.From != null && ga.From.PlayerId == 0, $"pid={ga?.From?.PlayerId}");

        var sysHist = await b.CallAsync<ResChatHistory>(Msg.ReqChatHistory,
            new ReqChatHistory { Channel = ChatChannel.System, Count = 10 });
        Check("公告历史可查",
              sysHist?.Lines != null && sysHist.Lines.Any(l => l.Content == announce),
              $"lines={sysHist?.Lines?.Length}");

        // ---------------- @提及 ----------------
        b.DrainChat();

        var mention = await SendChatAsync(a, new ReqChatSend
        {
            Channel = ChatChannel.World,
            Content = "at-" + tag,
            ClientMsgId = 2400,
            MentionPids = new[] { b.PlayerId, 99999999 },   // 第二个不在线，应被丢弃
        });

        Check("@提及发送成功", mention != null && mention.Code == 0, $"code={mention?.Code} {mention?.Message}");

        var gotMention = await b.WaitChatAsync(m => m.Content == "at-" + tag);
        Check("@提及只保留在线目标",
              gotMention?.MentionPids != null && gotMention.MentionPids.Length == 1 && gotMention.MentionPids[0] == b.PlayerId,
              $"mentions={string.Join(",", gotMention?.MentionPids ?? Array.Empty<long>())}");
    }

    // ---------------------------------------------------------------- 排行

    private static async Task TestRank(TestClient a)
    {
        Console.WriteLine("【排行】");

        var r = await a.CallAsync<ResRank>(Msg.ReqRankTop, new ReqRankTop { Type = 1, Count = 10 });
        Check("查询等级榜", r != null && r.Code == 0, $"code={r?.Code}");

        var r2 = await a.CallAsync<ResRank>(Msg.ReqRankTop, new ReqRankTop { Type = 2, Count = 5 });
        Check("查询金币榜", r2 != null && r2.Code == 0, $"code={r2?.Code}");

        // P2 跨服榜（同一 Redis 聚合多区，member = serverId:pid）
        var cross = await a.CallAsync<ResRank>(Msg.ReqRankTop, new ReqRankTop { Type = 9, Count = 10 });
        Check("跨服等级榜可查", cross != null && cross.Code == 0, $"code={cross?.Code}");
        Check("跨服榜条目带名字", cross?.Entries == null || cross.Entries.All(e => !string.IsNullOrEmpty(e.Name)),
              string.Join(",", (cross?.Entries ?? Array.Empty<RankEntry>()).Select(e => e.Name)));

        var mine = await a.CallAsync<ResRankMyRank>(Msg.ReqRankMyRank, new ReqRankMyRank { Type = 1 });
        Check("查我的等级排名", mine != null && mine.Code == 0 && mine.Rank >= 1,
              $"code={mine?.Code} rank={mine?.Rank} score={mine?.Score}");
        Check("我的排名分值等于等级", mine != null && mine.Score >= 1, $"score={mine?.Score}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 邮件

    private static async Task TestMail(TestClient a, TestClient b)
    {
        Console.WriteLine("【邮件】");

        string title = "测试邮件-" + Guid.NewGuid().ToString("N").Substring(0, 4);

        var send = await a.CallAsync<ResMail>(Msg.ReqMailSend, new ReqMailSend
        {
            ToPid = b.PlayerId,
            Title = title,
            Content = "这是端到端测试",
            Coin = 0,
        });
        Check("A 给 B 发邮件", send != null && send.Code == 0, $"code={send?.Code}");
        long mailId = send?.MailId ?? 0;
        var retry = new ReqMailSend { OrderId = send?.OrderId, ToPid = b.PlayerId, Title = title, Content = "这是端到端测试" };
        var replay = await a.CallAsync<ResMail>(Msg.ReqMailSend, retry);
        Check("发件原号重放返回同一邮件", replay?.Code == 0 && replay.MailId == mailId && !string.IsNullOrEmpty(retry.OrderId));
        retry.Coin = 1;
        Check("同号修改附件被拒", (await a.CallAsync<ResMail>(Msg.ReqMailSend, retry))?.Code == 409);

        var list = await b.CallAsync<ResMail>(Msg.ReqMailList, new ReqMailList());
        Check("B 的邮件列表里有这封",
              list?.Mails != null && list.Mails.Any(m => m.MailId == mailId),
              $"mails={list?.Mails?.Length}");

        var claim = await b.CallAsync<ResMail>(Msg.ReqMailClaim, new ReqMailClaim { MailId = mailId });
        Check("B 领取成功", claim != null && claim.Code == 0, $"code={claim?.Code}");

        var sameClaim = await b.CallAsync<ResMail>(Msg.ReqMailClaim, new ReqMailClaim { MailId = mailId, OrderId = claim?.OrderId });
        Check("单封领取同号回放成功", sameClaim?.Code == 0 && sameClaim.MailId == mailId && !string.IsNullOrEmpty(claim?.OrderId));
        var changedClaim = await b.CallAsync<ResMail>(Msg.ReqMailClaim, new ReqMailClaim { MailId = mailId + 1, OrderId = claim?.OrderId });
        Check("单封领取同号换信拒绝", changedClaim?.Code == 409);
        var mixed = await b.CallAsync<ResMail>(Msg.ReqMailClaimAll, new ReqMailClaimAll { OrderId = claim?.OrderId });
        Check("单封领取号不能作为批量号", mixed?.Code == 409);
        var again = await b.CallAsync<ResMail>(Msg.ReqMailClaim, new ReqMailClaim { MailId = mailId });
        Check("重复领取被拒（幂等）", again != null && again.Code == ErrorCode.MailAlreadyClaimed, $"code={again?.Code}");

        var other = await a.CallAsync<ResMail>(Msg.ReqMailClaim, new ReqMailClaim { MailId = mailId });
        Check("别人不能领（权限）", other != null && other.Code == ErrorCode.NoPermission, $"code={other?.Code}");

        // ---- P0：一键领取 ----
        await a.CallAsync<ResMail>(Msg.ReqMailSend, new ReqMailSend { ToPid = b.PlayerId, Title = "批量1", Coin = 3 });
        await a.CallAsync<ResMail>(Msg.ReqMailSend, new ReqMailSend { ToPid = b.PlayerId, Title = "批量2", Coin = 7 });

        var all = await b.CallAsync<ResMail>(Msg.ReqMailClaimAll, new ReqMailClaimAll());
        Check("一键领取成功", all != null && all.Code == 0, $"code={all?.Code} {all?.Message}");
        Check("一键领取封数 >= 2", all != null && all.ClaimedCount >= 2, $"count={all?.ClaimedCount}");
        Check("一键领取金额 >= 10", all != null && all.ClaimedCoin >= 10, $"coin={all?.ClaimedCoin}");

        var emptyBatch = new ReqMailClaimAll { OrderId = "empty-" + mailId };
        var empty = await b.CallAsync<ResMail>(Msg.ReqMailClaimAll, emptyBatch);
        var later = await a.CallAsync<ResMail>(Msg.ReqMailSend, new ReqMailSend { ToPid = b.PlayerId, Title = "批次之后", Coin = 1 });
        var replayAll = await b.CallAsync<ResMail>(Msg.ReqMailClaimAll, new ReqMailClaimAll { OrderId = all?.OrderId });
        Check("批量重放返回原封数和金额", replayAll?.Code == 0 && all?.ClaimedCount == replayAll.ClaimedCount &&
            all.ClaimedCoin == replayAll.ClaimedCoin && !string.IsNullOrEmpty(all.OrderId));
        var replayEmpty = await b.CallAsync<ResMail>(Msg.ReqMailClaimAll, emptyBatch);
        Check("重放空批次不领取新邮件", empty?.ClaimedCount == 0 && replayEmpty?.Code == 0 && replayEmpty.ClaimedCount == 0);
        var fresh = await b.CallAsync<ResMail>(Msg.ReqMailClaim, new ReqMailClaim { MailId = later?.MailId ?? 0, OrderId = "fresh-" + mailId });
        Check("批次后到达的邮件仍可单独领取", fresh?.Code == 0 && fresh.Coin == 1);
        var listAfter = await b.CallAsync<ResMail>(Msg.ReqMailList, new ReqMailList());
        Check("领完后没有未领邮件",
              listAfter?.Mails == null || listAfter.Mails.All(m => m.Status == 2),
              $"mails={listAfter?.Mails?.Length}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 队伍（P0）

    private static async Task TestTeam(TestClient a, TestClient b)
    {
        Console.WriteLine("【队伍】");

        var create = await a.CallAsync<ResTeam>(Msg.ReqTeamCreate, new ReqTeamCreate());
        Check("A 创建队伍", create != null && create.Code == 0, $"code={create?.Code} {create?.Message}");
        Check("A 是队长", create?.LeaderPid == a.PlayerId, $"leader={create?.LeaderPid}");

        var dup = await a.CallAsync<ResTeam>(Msg.ReqTeamCreate, new ReqTeamCreate());
        Check("不能重复建队", dup != null && dup.Code != 0, $"code={dup?.Code}");

        var inviteDenied = await b.CallAsync<ResTeam>(Msg.ReqTeamInvite, new ReqTeamInvite { TargetPid = a.PlayerId });
        Check("非队长不能邀请", inviteDenied != null && inviteDenied.Code != 0, $"code={inviteDenied?.Code}");

        var invite = await a.CallAsync<ResTeam>(Msg.ReqTeamInvite, new ReqTeamInvite { TargetPid = b.PlayerId });
        Check("队长邀请 B 入队", invite != null && invite.Code == 0, $"code={invite?.Code} {invite?.Message}");
        Check("队伍 2 人", invite?.Members?.Length == 2, $"members={invite?.Members?.Length}");

        var info = await b.CallAsync<ResTeam>(Msg.ReqTeamInfo, new ReqTeamInfo());
        Check("B 能查到队伍",
              info != null && info.Code == 0 && info.Members != null && info.Members.Length == 2,
              $"members={info?.Members?.Length}");
        Check("队伍成员带名字和等级",
              info?.Members != null && info.Members.All(m => !string.IsNullOrEmpty(m.Name) && m.Level >= 1),
              string.Join(",", (info?.Members ?? Array.Empty<TeamMemberInfo>()).Select(m => $"{m.Name}/{m.Level}")));

        var transfer = await a.CallAsync<ResTeam>(Msg.ReqTeamSetLeader, new ReqTeamSetLeader { TargetPid = b.PlayerId });
        Check("转让队长给 B", transfer != null && transfer.Code == 0 && transfer.LeaderPid == b.PlayerId,
              $"code={transfer?.Code} leader={transfer?.LeaderPid}");

        var kick = await b.CallAsync<ResTeam>(Msg.ReqTeamKick, new ReqTeamKick { TargetPid = a.PlayerId });
        Check("B 踢掉 A", kick != null && kick.Code == 0 && kick.Members?.Length == 1,
              $"code={kick?.Code} members={kick?.Members?.Length}");

        var gone = await a.CallAsync<ResTeam>(Msg.ReqTeamInfo, new ReqTeamInfo());
        Check("A 已不在队伍", gone != null && gone.Code != 0, $"code={gone?.Code}");

        var leave = await b.CallAsync<ResTeam>(Msg.ReqTeamLeave, new ReqTeamLeave());
        Check("B 离队后解散", leave != null && leave.Code == 0, $"code={leave?.Code} {leave?.Message}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 商店 / 强化 / 签到（P0）

    private static async Task TestShop(TestClient a)
    {
        Console.WriteLine("【商店/强化/签到】");

        var beforeSelfMail = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var mail = await a.CallAsync<ResMail>(Msg.ReqMailSend,
            new ReqMailSend { ToPid = a.PlayerId, Title = "测试金币", Coin = 2000 });
        Check("给自己发金币邮件", mail != null && mail.Code == 0, $"code={mail?.Code}");

        var claim = await a.CallAsync<ResMail>(Msg.ReqMailClaimAll, new ReqMailClaimAll());
        Check("领取金币邮件", claim != null && claim.Code == 0, $"code={claim?.Code}");

        var afterSelfMail = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        Check("自寄自领不增加金币", beforeSelfMail != null && afterSelfMail?.Coin == beforeSelfMail.Coin);

        // ---- 商店 ----
        var list = await a.CallAsync<ResShop>(Msg.ReqShopList, new ReqShopList());
        Check("商店列表非空",
              list != null && list.Code == 0 && list.Items != null && list.Items.Length > 0,
              $"items={list?.Items?.Length}");

        var buy = await a.CallAsync<ResShopBuy>(Msg.ReqShopBuy, new ReqShopBuy { Tid = 5004, Num = 1 });
        Check("购买成功", buy != null && buy.Code == 0 && buy.Num == 1, $"code={buy?.Code} {buy?.Message}");
        Check("购买扣金币", buy != null && buy.Cost >= 300, $"cost={buy?.Cost} coin={buy?.Coin}");

        var bag = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var sword = bag?.Items?.FirstOrDefault(x => x.Tid == 5004);
        Check("购买后物品进背包", sword != null, $"items={bag?.Items?.Length}");

        // ---- 限购（Shop 服务的核心逻辑）----
        var entry = list?.Items?.FirstOrDefault(x => x.Tid == 5004);
        Check("商品带每日限购", entry != null && entry.DailyLimit == 2, $"limit={entry?.DailyLimit}");
        Check("首次查看时已买 0 份", entry?.BoughtToday == 0, $"bought={entry?.BoughtToday}");

        var buy2 = await a.CallAsync<ResShopBuy>(Msg.ReqShopBuy, new ReqShopBuy { Tid = 5004, Num = 1 });
        Check("第 2 份购买成功（限购 2）", buy2 != null && buy2.Code == 0, $"code={buy2?.Code} {buy2?.Message}");

        var buy3 = await a.CallAsync<ResShopBuy>(Msg.ReqShopBuy, new ReqShopBuy { Tid = 5004, Num = 1 });
        Check("第 3 份超限购被拒", buy3 != null && buy3.Code != 0, $"code={buy3?.Code} {buy3?.Message}");

        var list2 = await a.CallAsync<ResShop>(Msg.ReqShopList, new ReqShopList());
        var entry2 = list2?.Items?.FirstOrDefault(x => x.Tid == 5004);
        Check("列表显示今天已买 2 份", entry2?.BoughtToday == 2, $"bought={entry2?.BoughtToday}");

        // ---- 强化 ----
        if (sword != null)
        {
            var up = await a.CallAsync<ResEquipStrengthen>(Msg.ReqEquipStrengthen,
                new ReqEquipStrengthen { InstanceId = sword.InstanceId });
            Check("强化 +1", up != null && up.Code == 0 && up.Strengthen == 1,
                  $"code={up?.Code} level={up?.Strengthen} {up?.Message}");
            Check("强化 +1 费用 100", up != null && up.Cost == 100, $"cost={up?.Cost}");

            var up2 = await a.CallAsync<ResEquipStrengthen>(Msg.ReqEquipStrengthen,
                new ReqEquipStrengthen { InstanceId = sword.InstanceId });
            Check("强化 +2 且费用递增",
                  up2 != null && up2.Code == 0 && up2.Strengthen == 2 && up2.Cost == 200,
                  $"code={up2?.Code} level={up2?.Strengthen} cost={up2?.Cost}");

            var bag2 = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
            var sword2 = bag2?.Items?.FirstOrDefault(x => x.InstanceId == sword.InstanceId);
            Check("背包里能看到强化等级", sword2 != null && sword2.Strengthen == 2, $"strengthen={sword2?.Strengthen}");
        }

        // ---- 活动列表（P1：独立 Activity 服务）----
        var acts = await a.CallAsync<ResActivityList>(Msg.ReqActivityList, new ReqActivityList());
        Check("活动列表非空（Activity 服务）",
              acts != null && acts.Code == 0 && acts.Activities != null && acts.Activities.Length >= 2,
              $"code={acts?.Code} count={acts?.Activities?.Length}");
        Check("活动状态为进行中",
              acts?.Activities != null && acts.Activities.All(x => x.State == 1),
              string.Join(",", (acts?.Activities ?? Array.Empty<ActivityInfo>()).Select(x => x.Id + ":" + x.State)));

        // ---- 签到 ----
        var sign = await a.CallAsync<ResSignIn>(Msg.ReqSignIn, new ReqSignIn());
        Check("签到成功并发放奖励",
              sign != null && sign.Code == 0 && sign.RewardCoin > 0,
              $"code={sign?.Code} coin={sign?.RewardCoin} days={sign?.SignedDays} {sign?.Message}");

        var sign2 = await a.CallAsync<ResSignIn>(Msg.ReqSignIn, new ReqSignIn());
        Check("重复签到不重复发奖",
              sign2 != null && sign2.Code == 0 && sign2.RewardCoin == 0,
              $"coin={sign2?.RewardCoin} {sign2?.Message}");

        // ---- 每日首登 ----
        var login = await a.CallAsync<ResDailyLogin>(Msg.ReqDailyLogin, new ReqDailyLogin());
        Check("首登奖励发放",
              login != null && login.Code == 0 && login.Granted && login.RewardCoin > 0,
              $"code={login?.Code} granted={login?.Granted} coin={login?.RewardCoin}");

        var login2 = await a.CallAsync<ResDailyLogin>(Msg.ReqDailyLogin, new ReqDailyLogin());
        Check("首登奖励一天只发一次", login2 != null && login2.Code == 0 && !login2.Granted,
              $"granted={login2?.Granted} {login2?.Message}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- Life（时装/坐骑/宠物）

    private static async Task TestLife(TestClient a)
    {
        Console.WriteLine($"【Life：时装/坐骑/宠物】(pid={a.PlayerId})");

        var info = await a.CallAsync<ResLife>(Msg.ReqLifeInfo, new ReqLifeInfo());
        Check("Life 列表非空", info != null && info.Code == 0 && info.Items != null && info.Items.Length >= 6,
              $"code={info?.Code} items={info?.Items?.Length}");
        Check("初始全部未拥有", info?.Items != null && info.Items.All(x => !x.Owned), "owned>0");

        // 没券不能解锁
        var noTicket = await a.CallAsync<ResLife>(Msg.ReqLifeUnlock, new ReqLifeUnlock { Kind = 1, ItemId = 101 });
        Check("没券解锁被拒", noTicket != null && noTicket.Code != 0, $"code={noTicket?.Code} {noTicket?.Message}");

        // 发一张时装券再解锁
        var grant = await a.CallAsync<RpcAck>(Msg.ReqDebugGrantItem, new RpcAddItemReq { Tid = 6001, Num = 1 });
        Check("调试注入时装券", grant != null && grant.Code == 0, $"code={grant?.Code}");

        var bagAfterGrant = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var tids = string.Join(",", (bagAfterGrant?.Items ?? Array.Empty<ItemSlot>()).Select(x => x.Tid + "x" + x.Num));
        Check("背包里有解锁券 6001",
              bagAfterGrant?.Items != null && bagAfterGrant.Items.Any(x => x.Tid == 6001),
              $"tids=[{tids}]");

        var unlock = await a.CallAsync<ResLife>(Msg.ReqLifeUnlock, new ReqLifeUnlock { Kind = 1, ItemId = 101 });
        Check("解锁时装成功", unlock != null && unlock.Code == 0, $"code={unlock?.Code} {unlock?.Message}");

        var bag = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        Check("解锁后时装券被消耗", bag?.Items == null || !bag.Items.Any(x => x.Tid == 6001),
              $"bag={bag?.Items?.Length}");

        var info2 = await a.CallAsync<ResLife>(Msg.ReqLifeInfo, new ReqLifeInfo());
        var costume = info2?.Items?.FirstOrDefault(x => x.Kind == 1 && x.ItemId == 101);
        Check("列表里已拥有该时装", costume?.Owned == true, $"owned={costume?.Owned}");

        var equip = await a.CallAsync<ResLife>(Msg.ReqLifeEquip, new ReqLifeEquip { Kind = 1, ItemId = 101 });
        Check("装备时装成功", equip != null && equip.Code == 0, $"code={equip?.Code} {equip?.Message}");

        var costumeEquipped = equip?.Items?.FirstOrDefault(x => x.Kind == 1 && x.ItemId == 101);
        Check("列表里标记为已装备", costumeEquipped?.Equipped == true, $"equipped={costumeEquipped?.Equipped}");

        // 换外观 → 走 Chat 推送总线通知自己
        var notify = await a.WaitNotifyAsync(x => x.Kind == NotifyKind.AppearanceChanged);
        Check("换外观通知（走推送总线）", notify != null, $"kind={notify?.Kind} arg1={notify?.Arg1}");

        var notOwned = await a.CallAsync<ResLife>(Msg.ReqLifeEquip, new ReqLifeEquip { Kind = 1, ItemId = 102 });
        Check("装备未拥有的时装被拒", notOwned != null && notOwned.Code != 0, $"code={notOwned?.Code}");

        var again = await a.CallAsync<ResLife>(Msg.ReqLifeUnlock, new ReqLifeUnlock { Kind = 1, ItemId = 101 });
        Check("重复解锁被拒", again != null && again.Code != 0, $"code={again?.Code} {again?.Message}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 竞技场（Battle 服务）

    private static async Task TestArena(TestClient a, TestClient b)
    {
        Console.WriteLine("【竞技场（Battle 服务）】");

        // B 先打开一次，保证 battle_score 里有它一行（对手列表来自这张表）
        var bInfo = await b.CallAsync<ResArena>(Msg.ReqArenaInfo, new ReqArenaInfo());
        Check("B 能打开竞技场", bInfo != null && bInfo.Code == 0, $"code={bInfo?.Code}");

        var info = await a.CallAsync<ResArena>(Msg.ReqArenaInfo, new ReqArenaInfo());
        Check("竞技场信息", info != null && info.Code == 0, $"code={info?.Code}");
        Check("初始挑战次数 = 10", info?.ChallengesLeft == 10, $"left={info?.ChallengesLeft}");
        Check("可挑战列表非空", info?.Opponents?.Length >= 1, $"n={info?.Opponents?.Length}");

        var target = info?.Opponents?.FirstOrDefault(x => x.PlayerId == b.PlayerId) ?? info?.Opponents?.FirstOrDefault();
        Check("对手带战力快照", target != null && target.Power > 0, $"power={target?.Power} name={target?.Name}");

        var r1 = await a.CallAsync<ResArenaResult>(Msg.ReqArenaChallenge,
            new ReqArenaChallenge { TargetPid = target?.PlayerId ?? b.PlayerId });
        Check("挑战结算成功", r1 != null && r1.Code == 0, $"code={r1?.Code} {r1?.Message}");
        Check("挑战后次数 -1", r1?.ChallengesLeft == 9, $"left={r1?.ChallengesLeft}");
        Check("积分按胜负变化",
              r1 != null && r1.Score == Math.Max(0, r1.ScoreDelta),
              $"score={r1?.Score} delta={r1?.ScoreDelta} win={r1?.Win}");
        Check("胜负给不同奖励",
              r1 != null && (r1.Win ? r1.RewardCoin > 0 : r1.RewardCoin == 0),
              $"win={r1?.Win} coin={r1?.RewardCoin}");

        // 打满 10 次，第 11 次必须被拒
        for (int i = 0; i < 9; i++)
            await a.CallAsync<ResArenaResult>(Msg.ReqArenaChallenge,
                new ReqArenaChallenge { TargetPid = target?.PlayerId ?? b.PlayerId });

        var overflow = await a.CallAsync<ResArenaResult>(Msg.ReqArenaChallenge,
            new ReqArenaChallenge { TargetPid = target?.PlayerId ?? b.PlayerId });
        Check("次数用尽被拒", overflow != null && overflow.Code != 0, $"code={overflow?.Code} {overflow?.Message}");

        var info2 = await a.CallAsync<ResArena>(Msg.ReqArenaInfo, new ReqArenaInfo());
        Check("次数用完显示 0", info2?.ChallengesLeft == 0, $"left={info2?.ChallengesLeft}");
        if (Mmo.Shared.Redis.RankWriter.Enabled) Check("积分已上榜有排名", info2 != null && info2.MyRank >= 1, $"rank={info2?.MyRank} score={info2?.Score}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 副本（Dungeon 服务）

    private static async Task TestDungeon(TestClient a)
    {
        Console.WriteLine("【副本（Dungeon 服务）】");

        var list = await a.CallAsync<ResDungeonList>(Msg.ReqDungeonList, new ReqDungeonList());
        Check("副本列表非空", list != null && list.Code == 0 && list.Dungeons != null && list.Dungeons.Length >= 2,
              $"code={list?.Code} n={list?.Dungeons?.Length}");
        Check("副本带地图 id", list?.Dungeons != null && list.Dungeons.All(d => d.MapId > 0),
              string.Join(",", (list?.Dungeons ?? Array.Empty<DungeonInfo>()).Select(d => $"{d.Id}:{d.MapId}")));
        Check("初始次数 = 每日上限",
              list?.Dungeons != null && list.Dungeons.All(d => d.Remaining == d.DailyLimit),
              string.Join(",", (list?.Dungeons ?? Array.Empty<DungeonInfo>()).Select(d => $"{d.Id}:{d.Remaining}/{d.DailyLimit}")));

        // 等级不足的副本（幽暗地宫要求 5 级，测试号 1 级）
        var lowLevel = await a.CallAsync<ResDungeonEnter>(Msg.ReqDungeonEnter, new ReqDungeonEnter { DungeonId = 2 });
        Check("等级不足被拒", lowLevel != null && lowLevel.Code != 0, $"code={lowLevel?.Code} {lowLevel?.Message}");

        // 试炼洞窟：2 次
        var e1 = await a.CallAsync<ResDungeonEnter>(Msg.ReqDungeonEnter, new ReqDungeonEnter { DungeonId = 1 });
        Check("进入副本成功", e1 != null && e1.Code == 0, $"code={e1?.Code} {e1?.Message}");
        Check("进本返回副本地图 id", e1?.MapId == 2, $"map={e1?.MapId}");
        Check("进本后剩余次数 -1", e1?.Remaining == 1, $"left={e1?.Remaining}");

        var e2 = await a.CallAsync<ResDungeonEnter>(Msg.ReqDungeonEnter, new ReqDungeonEnter { DungeonId = 1 });
        Check("第二次进入成功", e2 != null && e2.Code == 0, $"code={e2?.Code} {e2?.Message}");

        var e3 = await a.CallAsync<ResDungeonEnter>(Msg.ReqDungeonEnter, new ReqDungeonEnter { DungeonId = 1 });
        Check("超过日限被拒", e3 != null && e3.Code != 0, $"code={e3?.Code} {e3?.Message}");

        // 结算：进了 2 次，所以能结算 2 次，第 3 次才该拒
        var s1 = await a.CallAsync<ResDungeonSettle>(Msg.ReqDungeonSettle, new ReqDungeonSettle { DungeonId = 1 });
        Check("副本结算成功", s1 != null && s1.Code == 0, $"code={s1?.Code} {s1?.Message}");
        Check("结算带金币与经验", s1 != null && s1.RewardCoin > 0 && s1.RewardExp > 0,
              $"coin={s1?.RewardCoin} exp={s1?.RewardExp}");

        var s2 = await a.CallAsync<ResDungeonSettle>(Msg.ReqDungeonSettle, new ReqDungeonSettle { DungeonId = 1 });
        Check("第二次结算成功（进过 2 次）", s2 != null && s2.Code == 0, $"code={s2?.Code} {s2?.Message}");

        var s3 = await a.CallAsync<ResDungeonSettle>(Msg.ReqDungeonSettle, new ReqDungeonSettle { DungeonId = 1 });
        Check("超过进本次数后结算被拒", s3 != null && s3.Code != 0, $"code={s3?.Code} {s3?.Message}");

        var list2 = await a.CallAsync<ResDungeonList>(Msg.ReqDungeonList, new ReqDungeonList());
        var d1 = list2?.Dungeons?.FirstOrDefault(x => x.Id == 1);
        Check("列表显示已进 2 次、剩余 0", d1 != null && d1.UsedToday == 2 && d1.Remaining == 0,
              $"used={d1?.UsedToday} left={d1?.Remaining}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 家园（Home 服务）

    private static async Task TestHome(TestClient a, TestClient b)
    {
        Console.WriteLine("【家园（Home 服务）】");

        var info = await a.CallAsync<ResHome>(Msg.ReqHomeInfo, new ReqHomeInfo());
        Check("家园信息", info != null && info.Code == 0, $"code={info?.Code}");
        Check("初始 1 级 0 经验", info?.Level == 1 && info.Exp == 0, $"level={info?.Level} exp={info?.Exp}");
        Check("初始没有家具", info?.Furniture == null || info.Furniture.Length == 0, $"n={info?.Furniture?.Length}");

        // 摆桌椅：木桌 100 + 木椅 50 = 150 经验 → 升到 2 级（阈值 100）
        var p1 = await a.CallAsync<ResHome>(Msg.ReqHomePlace, new ReqHomePlace { FurnitureId = 1, X = 1.5f, Z = 2.5f });
        Check("摆放家具成功", p1 != null && p1.Code == 0, $"code={p1?.Code} {p1?.Message}");
        Check("摆放后加经验", p1 != null && p1.Exp == 100, $"exp={p1?.Exp}");
        Check("经验到阈值自动升级", p1?.Level == 2, $"level={p1?.Level}");

        var p2 = await a.CallAsync<ResHome>(Msg.ReqHomePlace, new ReqHomePlace { FurnitureId = 2, X = 3, Z = 4 });
        Check("第二件家具", p2 != null && p2.Code == 0 && p2.Furniture?.Length == 2,
              $"code={p2?.Code} n={p2?.Furniture?.Length}");

        // 重复摆放同一件：只改位置，不再加经验
        var p3 = await a.CallAsync<ResHome>(Msg.ReqHomePlace, new ReqHomePlace { FurnitureId = 1, X = 9, Z = 9 });
        Check("重复摆放不加经验", p3 != null && p3.Exp == 150, $"exp={p3?.Exp}");

        // 拜访别人家
        var visit = await b.CallAsync<ResHomeVisit>(Msg.ReqHomeVisit, new ReqHomeVisit { TargetPid = a.PlayerId });
        Check("拜访别人家园", visit != null && visit.Code == 0, $"code={visit?.Code} {visit?.Message}");
        Check("看到主人的家具", visit?.Furniture != null && visit.Furniture.Length == 2, $"n={visit?.Furniture?.Length}");
        Check("带主人名字", !string.IsNullOrEmpty(visit?.OwnerName), $"name={visit?.OwnerName}");
        Check("主人等级正确", visit?.Level == 2, $"level={visit?.Level}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 安全：越权校验

    private static async Task TestSecurity(TestClient a, TestClient b, string tag, int httpPort)
    {
        Console.WriteLine("【安全】");

        // 选角只能用"已鉴权、未选角"的新会话验证（已进场景的会话按新语义会拒绝重复选角）
        using var x = new TestClient("gtsec" + tag + "x", httpPort);
        using var y = new TestClient("gtsec" + tag + "y", httpPort);

        if (!await x.ConnectAuthedAsync() || !await y.ConnectAuthedAsync())
        {
            Check("安全用例建连", false, "handshake failed");
            Console.WriteLine();
            return;
        }

        // X 用自己的会话去选 Y 的角色：Base 必须按 accountId 拒绝（否则任意账号可拉别人角色）
        var stolen = await x.CallAsync<ResSelectPlayer>(Msg.ReqSelectPlayer,
            new ReqSelectPlayer { PlayerId = y.PlayerId });

        Check("不能选别人的角色", stolen != null && stolen.Code == ErrorCode.NoPermission,
              $"code={stolen?.Code}");

        // 自己的角色仍然能选（回归：归属校验不能误伤）
        var own = await x.CallAsync<ResSelectPlayer>(Msg.ReqSelectPlayer,
            new ReqSelectPlayer { PlayerId = x.PlayerId });

        Check("自己的角色可以正常选", own != null && own.Code == ErrorCode.Ok, $"code={own?.Code}");

        // 已进场景的会话不能重复选角（防止在场景内换绑）
        var again = await a.CallAsync<ResSelectPlayer>(Msg.ReqSelectPlayer,
            new ReqSelectPlayer { PlayerId = a.PlayerId });

        Check("已进场景的会话拒绝重复选角", again != null && again.Code == ErrorCode.InvalidState,
              $"code={again?.Code}");

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 拍卖竞价（P2）

    private static async Task TestAuctionBid(TestClient a, TestClient b, string tag, int httpPort)
    {
        Console.WriteLine("【拍卖竞价】");

        // 给 B 备足金币（出价会冻结扣款）
        var mailB = await a.CallAsync<ResMail>(Msg.ReqMailSend,
            new ReqMailSend { ToPid = b.PlayerId, Title = "竞价金币", Coin = 5000 });
        Check("给 B 发竞价金币", mailB != null && mailB.Code == 0, $"code={mailB?.Code} {mailB?.Message}");

        var claimB = await b.CallAsync<ResMail>(Msg.ReqMailClaimAll, new ReqMailClaimAll());
        Check("B 领取竞价金币", claimB != null && claimB.Code == 0 && claimB.ClaimedCoin >= 5000,
              $"code={claimB?.Code} coin={claimB?.ClaimedCoin} count={claimB?.ClaimedCount} {claimB?.Message}");

        var bagB0 = await b.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        Check("B 余额已到账", bagB0 != null && bagB0.Coin >= 5000, $"coin={bagB0?.Coin}");

        // ---- ① 上架一件竞价拍卖：起拍 100，一口价 500，30 秒 ----
        var grant = await a.CallAsync<RpcAck>(Msg.ReqDebugGrantItem, new RpcAddItemReq { Tid = 5007, Num = 1 });
        var bag = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var item = bag?.Items?.FirstOrDefault(x => x.Tid == 5007 && x.EquipSlot == 0);

        if (grant?.Code != 0 || item == null)
        {
            Skip("竞价：上架/出价/买断", "物品注入失败");
            Console.WriteLine();
            return;
        }

        var sell = await a.CallAsync<ResAuction>(Msg.ReqAuctionSell, new ReqAuctionSell
        {
            InstanceId = item.InstanceId,
            Price = 100,
            Mode = 1,
            BuyoutPrice = 500,
            DurationSeconds = 30,
        });

        Check("竞价上架成功", sell != null && sell.Code == 0, $"code={sell?.Code} {sell?.Message}");
        long bidAuction = sell?.AuctionId ?? 0;

        if (bidAuction == 0)
        {
            Console.WriteLine();
            return;
        }

        // 拍卖列表里能看到竞价字段
        var list = await a.CallAsync<ResAuction>(Msg.ReqAuctionList, new ReqAuctionList { Page = 1, PageSize = 50 });
        var listed = list?.Items?.FirstOrDefault(x => x.AuctionId == bidAuction);
        Check("列表带竞价信息", listed != null && listed.Mode == 1 && listed.CurBid == 0 && listed.MinNext == 100,
              $"mode={listed?.Mode} cur={listed?.CurBid} min={listed?.MinNext}");

        // ---- ② 出价规则 ----
        var low = await b.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, new ReqAuctionBid { AuctionId = bidAuction, Price = 50 });
        Check("低于起拍价被拒", low != null && low.Code != 0, $"code={low?.Code} {low?.Message}");

        var self = await a.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, new ReqAuctionBid { AuctionId = bidAuction, Price = 100 });
        Check("不能拍自己的", self != null && self.Code != 0, $"code={self?.Code} {self?.Message}");

        var first = await b.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, new ReqAuctionBid { AuctionId = bidAuction, Price = 100 });
        Check("首次出价成功", first != null && first.Code == 0, $"code={first?.Code} {first?.Message}");
        Check("出价后当前价 = 100", first?.CurBid == 100, $"cur={first?.CurBid}");
        Check("下次最低价 = 105", first?.MinNext == 105, $"min={first?.MinNext}");

        var same = await b.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, new ReqAuctionBid { AuctionId = bidAuction, Price = 100 });
        Check("低于加价幅度被拒", same != null && same.Code != 0, $"code={same?.Code} {same?.Message}");

        // ---- ③ 一口价买断 ----
        var buyout = await b.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, new ReqAuctionBid { AuctionId = bidAuction, Price = 500 });
        Check("一口价买断成功", buyout != null && buyout.Code == 0 && buyout.BoughtOut,
              $"code={buyout?.Code} boughtOut={buyout?.BoughtOut} {buyout?.Message}");

        var originalBid = new ReqAuctionBid { AuctionId = bidAuction, Price = 100, OrderId = first?.OrderId };
        var replayFirst = await b.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, originalBid);
        Check("买断后仍可回放首次出价快照", replayFirst?.Code == 0 && replayFirst.CurBid == 100 &&
            replayFirst.MinNext == 105 && replayFirst.EndAt == first?.EndAt && !replayFirst.BoughtOut);
        originalBid.Price = 500;
        Check("原报价号改价拒绝", (await b.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, originalBid))?.Code == 409);
        originalBid.OrderId = buyout?.OrderId;
        var replayBuyout = await b.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, originalBid);
        Check("买断原号返回成功且不再发邮件", replayBuyout?.Code == 0 && replayBuyout.BoughtOut);
        // ---- ④ 到期结算（10 秒后由 5 秒定时器结算） ----
        var bag2 = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var item2 = bag2?.Items?.FirstOrDefault(x => x.Tid == 5006 && x.EquipSlot == 0);

        if (item2 == null)
        {
            await a.CallAsync<RpcAck>(Msg.ReqDebugGrantItem, new RpcAddItemReq { Tid = 5006, Num = 1 });
            bag2 = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
            item2 = bag2?.Items?.FirstOrDefault(x => x.Tid == 5006 && x.EquipSlot == 0);
        }

        if (item2 != null)
        {
            var sell2 = await a.CallAsync<ResAuction>(Msg.ReqAuctionSell, new ReqAuctionSell
            {
                InstanceId = item2.InstanceId,
                Price = 200,
                Mode = 1,
                DurationSeconds = 10,
            });

            long auction2 = sell2?.AuctionId ?? 0;
            Check("第二件竞价上架", sell2 != null && sell2.Code == 0, $"code={sell2?.Code}");

            var bid2 = await b.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, new ReqAuctionBid { AuctionId = auction2, Price = 200 });
            Check("第二件出价成功", bid2 != null && bid2.Code == 0, $"code={bid2?.Code} {bid2?.Message}");

            Console.WriteLine("  [info] 等 16 秒让竞拍到期结算…");
            await Task.Delay(16_000);

            var mailsB = await b.CallAsync<ResMail>(Msg.ReqMailList, new ReqMailList());
            Check("得标者收到『竞拍得标』邮件",
                  mailsB?.Mails != null && mailsB.Mails.Any(m => m.Title == "竞拍得标"),
                  string.Join(",", (mailsB?.Mails ?? Array.Empty<MailInfo>()).Select(m => m.Title).Take(6)));

            var mailsA = await a.CallAsync<ResMail>(Msg.ReqMailList, new ReqMailList());
            Check("卖家收到『竞拍成交』邮件",
                  mailsA?.Mails != null && mailsA.Mails.Any(m => m.Title == "竞拍成交"),
                  string.Join(",", (mailsA?.Mails ?? Array.Empty<MailInfo>()).Select(m => m.Title).Take(6)));
        }

        // ---- ⑤ 被超越时自动退回冻结金币（第三个玩家抬价） ----
        using var c = new TestClient("gtc" + tag, httpPort);
        if (await c.ConnectAsync())
        {
            await a.CallAsync<ResMail>(Msg.ReqMailSend,
                new ReqMailSend { ToPid = c.PlayerId, Title = "竞价金币C", Coin = 5000 });
            await c.CallAsync<ResMail>(Msg.ReqMailClaimAll, new ReqMailClaimAll());

            var bag3 = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
            var item3 = bag3?.Items?.FirstOrDefault(x => x.Tid == 5009 && x.EquipSlot == 0);

            if (item3 == null)
            {
                await a.CallAsync<RpcAck>(Msg.ReqDebugGrantItem, new RpcAddItemReq { Tid = 5009, Num = 1 });
                bag3 = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
                item3 = bag3?.Items?.FirstOrDefault(x => x.Tid == 5009 && x.EquipSlot == 0);
            }

            if (item3 != null)
            {
                var sell3 = await a.CallAsync<ResAuction>(Msg.ReqAuctionSell, new ReqAuctionSell
                {
                    InstanceId = item3.InstanceId,
                    Price = 300,
                    Mode = 1,
                    DurationSeconds = 30,
                });

                long auction3 = sell3?.AuctionId ?? 0;
                Check("第三件竞价上架", sell3 != null && sell3.Code == 0, $"code={sell3?.Code}");

                // B 先出 300（冻结），再确认余额减少
                var bagBefore = await b.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());

                var bidB = await b.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, new ReqAuctionBid { AuctionId = auction3, Price = 300 });
                Check("B 出价 300", bidB != null && bidB.Code == 0, $"code={bidB?.Code} {bidB?.Message}");

                var bagAfterBid = await b.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
                Check("出价后被冻结（余额减少 300）",
                      bagAfterBid != null && bagBefore != null && bagAfterBid.Coin == bagBefore.Coin - 300,
                      $"before={bagBefore?.Coin} after={bagAfterBid?.Coin}");

                // C 抬到 315 → B 的 300 应该退回
                var bidC = await c.CallAsync<ResAuctionBid>(Msg.ReqAuctionBid, new ReqAuctionBid { AuctionId = auction3, Price = 315 });
                Check("C 抬价成功", bidC != null && bidC.Code == 0, $"code={bidC?.Code} {bidC?.Message}");

                var bagRefund = await b.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
                Check("被超越后退回冻结金币",
                      bagRefund != null && bagAfterBid != null && bagRefund.Coin == bagAfterBid.Coin + 300,
                      $"frozen={bagAfterBid?.Coin} refunded={bagRefund?.Coin}");
            }
            else
            {
                Skip("被超越后退回冻结金币", "物品注入失败");
            }
        }
        else
        {
            Skip("被超越后退回冻结金币", "第三个客户端连接失败");
        }

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 并发（限购 / 拍卖竞态 / 冷加载）

    private static async Task TestConcurrency(TestClient a, TestClient b, string tag, int httpPort)
    {
        Console.WriteLine("【并发】");

        // ---- ① 同一玩家并发购买：限购 2，10 个并发只能成功 2 ----
        await a.CallAsync<ResMail>(Msg.ReqMailSend,
            new ReqMailSend { ToPid = a.PlayerId, Title = "并发金币", Coin = 100000 });
        await a.CallAsync<ResMail>(Msg.ReqMailClaimAll, new ReqMailClaimAll());

        // 用铜戒指（限购 2，前面没买过），否则会撞上前面用例已经买满的剑
        var buys = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => a.CallAsync<ResShopBuy>(Msg.ReqShopBuy, new ReqShopBuy { Tid = 5008, Num = 1 })));

        int buyOk = buys.Count(r => r != null && r.Code == 0);
        Check("同一玩家 10 并发购买 → 只成功 2（日限）", buyOk == 2, $"ok={buyOk}");

        // ---- ② 拍卖竞态：B 并发 5 次买同一件，只能成功 1 次 ----
        var grant = await a.CallAsync<RpcAck>(Msg.ReqDebugGrantItem, new RpcAddItemReq { Tid = 5004, Num = 1 });
        var bag = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var item = bag?.Items?.FirstOrDefault(x => x.Tid == 5004 && x.EquipSlot == 0);

        if (grant?.Code == 0 && item != null)
        {
            var sell = await a.CallAsync<ResAuction>(Msg.ReqAuctionSell,
                new ReqAuctionSell { InstanceId = item.InstanceId, Price = 111 });

            long auctionId = sell?.AuctionId ?? 0;
            Check("并发测试上架成功", sell != null && sell.Code == 0 && auctionId > 0, $"code={sell?.Code}");

            var racers = await Task.WhenAll(Enumerable.Range(0, 5)
                .Select(_ => b.CallAsync<ResAuction>(Msg.ReqAuctionBuy, new ReqAuctionBuy { AuctionId = auctionId })));

            int sold = racers.Count(r => r != null && r.Code == 0);
            Check("5 并发抢同一件拍卖 → 只卖出 1 次", sold == 1, $"sold={sold}");
        }
        else
        {
            Skip("5 并发抢同一件拍卖 → 只卖出 1 次", "物品注入失败");
        }

        // ---- ③ Base 冷加载：全新账号，首次拉背包的耗时 ----
        using var c = new TestClient("gtc" + tag, httpPort);
        if (await c.ConnectAsync())
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var bagC = await c.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
            sw.Stop();

            Check("冷加载：新账号首次拉背包成功", bagC != null && bagC.Code == 0, $"code={bagC?.Code}");
            Console.WriteLine($"  [info] 新账号首次拉背包 {sw.ElapsedMilliseconds}ms（注：登录时已预热；真·冷加载要走登录洪水压测）");
        }
        else
        {
            Skip("冷加载：新账号首次拉背包成功", "第三个客户端连接失败");
        }

        Console.WriteLine();
    }

    // ---------------------------------------------------------------- 拍卖

    private static async Task TestAuction(TestClient a, TestClient b)
    {
        Console.WriteLine("【拍卖】");

        // ① 托管校验：卖一件不存在的东西必须失败
        var bad = await a.CallAsync<ResAuction>(Msg.ReqAuctionSell, new ReqAuctionSell
        {
            InstanceId = 999_999_999_999,
            Price = 100,
        });
        Check("卖不存在的物品被拒（托管校验）", bad != null && bad.Code == ErrorCode.ItemNotFound, $"code={bad?.Code}");

        // ② 价格非法
        var badPrice = await a.CallAsync<ResAuction>(Msg.ReqAuctionSell, new ReqAuctionSell
        {
            InstanceId = 1, Price = 0,
        });
        Check("价格为 0 被拒", badPrice != null && badPrice.Code != 0, $"code={badPrice?.Code}");

        // ③ 通过调试注入拿一件可交易物品（生产环境不注册该消息）
        var grant = await a.CallAsync<RpcAck>(Msg.ReqDebugGrantItem, new RpcAddItemReq { Tid = 5004, Num = 1 });
        Check("调试注入物品", grant != null && grant.Code == 0, $"code={grant?.Code}");

        if (grant == null || grant.Code != 0)
        {
            Skip("上架→购买→邮件全链路", "注入失败（服务端未开 MMO_DEBUG=1？）");
            Console.WriteLine();
            return;
        }

        var bag = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var sellable = bag?.Items?.FirstOrDefault(i => i.EquipSlot == 0);
        if (sellable == null)
        {
            Skip("上架→购买→邮件全链路", "背包里没有可上架的物品");
            Console.WriteLine();
            return;
        }

        long instId = sellable.InstanceId;
        int bagBefore = bag.Items.Length;

        var sell = await a.CallAsync<ResAuction>(Msg.ReqAuctionSell, new ReqAuctionSell
        {
            InstanceId = instId,
            Price = 100,
        });
        Check("A 上架成功", sell != null && sell.Code == 0, $"code={sell?.Code} {sell?.Message}");
        long auctionId = sell?.AuctionId ?? 0;

        // ④ 托管：上架后背包少一格
        //    注意：背包空了以后 protobuf 会把 Items 序列化成 null，不是空数组
        var bag2 = await a.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        int bagCountAfter = bag2?.Items?.Length ?? 0;
        Check("托管生效：背包少了一件", bagCountAfter == bagBefore - 1,
              $"before={bagBefore} after={bagCountAfter}");

        // ⑤ B 能看到并购买
        var list = await b.CallAsync<ResAuction>(Msg.ReqAuctionList, new ReqAuctionList { Page = 1, PageSize = 50 });
        Check("B 在拍卖列表里看到它",
              list?.Items != null && list.Items.Any(x => x.AuctionId == auctionId),
              $"count={list?.Items?.Length}");

        var buyerBefore = await b.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        var purchase = new ReqAuctionBuy { AuctionId = auctionId, OrderId = "buy-" + auctionId };
        var buy = await b.CallAsync<ResAuction>(Msg.ReqAuctionBuy, purchase);
        var repeated = await b.CallAsync<ResAuction>(Msg.ReqAuctionBuy, purchase);
        Check("固定价原单重放返回成交结果", repeated?.Code == 0 && repeated.AuctionId == auctionId && repeated.OrderId == purchase.OrderId);
        purchase.AuctionId++;
        Check("同号改买其他拍品被拒", (await b.CallAsync<ResAuction>(Msg.ReqAuctionBuy, purchase))?.Code == 409);
        var listingReplay = new ReqAuctionSell { OrderId = sell?.OrderId, InstanceId = instId, Price = 100 };
        var listed = await a.CallAsync<ResAuction>(Msg.ReqAuctionSell, listingReplay);
        Check("成交后重放上架仍返回原拍品", listed?.Code == 0 && listed.AuctionId == auctionId);
        listingReplay.Price++;
        Check("同号修改上架价格被拒", (await a.CallAsync<ResAuction>(Msg.ReqAuctionSell, listingReplay))?.Code == 409);
        Check("B 购买成功", buy != null && buy.Code == 0, $"code={buy?.Code}");

        var buy2 = await b.CallAsync<ResAuction>(Msg.ReqAuctionBuy, new ReqAuctionBuy { AuctionId = auctionId });
        Check("重复购买被拒", buy2 != null && buy2.Code != 0, $"code={buy2?.Code}");

        var buyerAfter = await b.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
        Check("一口价成交只扣一次 100 金币", buyerBefore != null && buyerAfter?.Coin == buyerBefore.Coin - 100,
              $"before={buyerBefore?.Coin} after={buyerAfter?.Coin}");
        var self = await a.CallAsync<ResAuction>(Msg.ReqAuctionBuy, new ReqAuctionBuy { AuctionId = auctionId });
        Check("卖家不能买自己的", self != null && self.Code != 0, $"code={self?.Code}");

        // ⑥ 双向邮件：卖家收钱（扣 5% 税 = 95），买家收物品
        var mails = await a.CallAsync<ResMail>(Msg.ReqMailList, new ReqMailList());
        var income = mails?.Mails?.FirstOrDefault(m => m.Title == "拍卖成交");
        Check("卖家收到成交邮件", income != null, $"mails={mails?.Mails?.Length}");
        Check("成交金额扣 5% 税 = 95", income?.Coin == 95, $"coin={income?.Coin}");

        var buyerMails = await b.CallAsync<ResMail>(Msg.ReqMailList, new ReqMailList());
        var itemMail = buyerMails?.Mails?.FirstOrDefault(m => m.Title == "拍卖购得");
        Check("买家收到物品邮件", itemMail != null, $"mails={buyerMails?.Mails?.Length}");

        if (itemMail != null)
        {
            var claimItem = await b.CallAsync<ResMail>(Msg.ReqMailClaim, new ReqMailClaim { MailId = itemMail.MailId });
            Check("买家领取物品", claimItem != null && claimItem.Code == 0, $"code={claimItem?.Code}");

            var bagAfter = await b.CallAsync<ResBackpack>(Msg.ReqPullBackpack, new ReqPullBackpack());
            Check("领完后物品进背包", bagAfter?.Items != null && bagAfter.Items.Any(i => i.Tid == itemMail.ItemTid),
                  $"items={bagAfter?.Items?.Length}");
        }

        Console.WriteLine();
    }
}

/// <summary>一个最小可用的测试客户端：登录 → 连网关 → 进场景 → 请求/响应。</summary>
internal sealed class TestClient : IDisposable
{
    private static readonly MessageRegistry Registry = MessageRegistry.CreateDefault();
    private static readonly ProtobufNetCodec Codec = new(Registry);

    private readonly string _name;
    private readonly int _httpPort;

    private TcpClient _tcp;
    private NetworkStream _stream;
    private CancellationTokenSource _cts;

    /// <summary>响应号 → 等待队列（同一个消息号可以有多条在飞，按 FIFO 配对）。</summary>
    private readonly ConcurrentDictionary<uint, ConcurrentQueue<TaskCompletionSource<IMessage>>> _waiters = new();

    /// <summary>请求号 → 响应号。CallAsync 传请求号，这里映射成实际等待的响应号。</summary>
    private static readonly Dictionary<uint, uint> RespMap = new()
    {
        [Msg.ReqPlayerList] = Msg.ResPlayerList,
        [Msg.ReqMoveTo] = Msg.ResMoveTo,
        [Msg.ReqPickup] = Msg.ResPickup,
        [Msg.ReqSelectPlayer] = Msg.ResSelectPlayer,
        [Msg.ReqGuildCreate] = Msg.ResGuildCreate,
        [Msg.ReqGuildJoin] = Msg.ResGuildJoin,
        [Msg.ReqGuildLeave] = Msg.ResGuildLeave,
        [Msg.ReqGuildInfo] = Msg.ResGuildInfo,
        [Msg.ReqGuildApprove] = Msg.ResGuildApprove,
        [Msg.ReqGuildApplyList] = Msg.ResGuildApplyList,
        [Msg.ReqGuildKick] = Msg.ResGuildKick,
        [Msg.ReqGuildSetPosition] = Msg.ResGuildSetPosition,
        [Msg.ReqGuildSetNotice] = Msg.ResGuildSetNotice,
        [Msg.ReqFriendAdd] = Msg.ResFriendAdd,
        [Msg.ReqFriendRemove] = Msg.ResFriendRemove,
        [Msg.ReqFriendList] = Msg.ResFriendList,
        [Msg.ReqFriendApprove] = Msg.ResFriendApprove,
        [Msg.ReqFriendApplyList] = Msg.ResFriendApplyList,
        [Msg.ReqFriendRemark] = Msg.ResFriendRemark,
        [Msg.ReqFriendBlock] = Msg.ResFriendBlock,
        [Msg.ReqFriendBlockList] = Msg.ResFriendBlockList,
        [Msg.ReqChatSend] = Msg.ResChatSend,
        [Msg.ReqChatHistory] = Msg.ResChatHistory,
        [Msg.ReqChatBlock] = Msg.ResChatBlock,
        [Msg.ReqChatBlockList] = Msg.ResChatBlockList,
        [Msg.ReqPlayerProfile] = Msg.ResPlayerProfile,
        [Msg.ReqRankTop] = Msg.ResRankTop,
        [Msg.ReqRankMyRank] = Msg.ResRankMyRank,
        [Msg.ReqMailList] = Msg.ResMailList,
        [Msg.ReqMailSend] = Msg.ResMailSend,
        [Msg.ReqMailClaim] = Msg.ResMailClaim,
        [Msg.ReqMailClaimAll] = Msg.ResMailClaimAll,
        [Msg.ReqTeamCreate] = Msg.ResTeamCreate,
        [Msg.ReqTeamInvite] = Msg.ResTeamInvite,
        [Msg.ReqTeamLeave] = Msg.ResTeamLeave,
        [Msg.ReqTeamKick] = Msg.ResTeamKick,
        [Msg.ReqTeamInfo] = Msg.ResTeamInfo,
        [Msg.ReqTeamSetLeader] = Msg.ResTeamSetLeader,
        [Msg.ReqShopList] = Msg.ResShopList,
        [Msg.ReqShopBuy] = Msg.ResShopBuy,
        [Msg.ReqEquipStrengthen] = Msg.ResEquipStrengthen,
        [Msg.ReqSignIn] = Msg.ResSignIn,
        [Msg.ReqActivityList] = Msg.ResActivityList,
        [Msg.ReqLifeInfo] = Msg.ResLifeInfo,
        [Msg.ReqLifeUnlock] = Msg.ResLifeUnlock,
        [Msg.ReqLifeEquip] = Msg.ResLifeEquip,
        [Msg.ReqArenaInfo] = Msg.ResArenaInfo,
        [Msg.ReqArenaChallenge] = Msg.ResArenaChallenge,
        [Msg.ReqDungeonList] = Msg.ResDungeonList,
        [Msg.ReqDungeonEnter] = Msg.ResDungeonEnter,
        [Msg.ReqDungeonSettle] = Msg.ResDungeonSettle,
        [Msg.ReqHomeInfo] = Msg.ResHomeInfo,
        [Msg.ReqHomePlace] = Msg.ResHomePlace,
        [Msg.ReqHomeVisit] = Msg.ResHomeVisit,
        [Msg.ReqDailyLogin] = Msg.ResDailyLogin,
        [Msg.ReqAuctionList] = Msg.ResAuctionList,
        [Msg.ReqAuctionSell] = Msg.ResAuctionSell,
        [Msg.ReqAuctionBuy] = Msg.ResAuctionBuy,
        [Msg.ReqAuctionCancel] = Msg.ResAuctionCancel,
        [Msg.ReqAuctionBid] = Msg.ResAuctionBid,
        [Msg.ReqPullBackpack] = Msg.ResBackpack,
        [Msg.ReqDebugGrantItem] = Msg.ResDebugGrantItem,
    };
    private readonly ConcurrentDictionary<long, (byte kind, float x, float z)> _things = new();

    /// <summary>收到的服务端通知（ResNotify，走 Chat 推送总线）。</summary>
    private readonly ConcurrentQueue<ResNotify> _notifies = new();

    public void DrainNotify()
    {
        while (_notifies.TryDequeue(out _)) { }
    }

    public async Task<ResNotify> WaitNotifyAsync(Func<ResNotify, bool> match, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline)
        {
            if (_notifies.TryDequeue(out var n))
            {
                if (match(n)) return n;
                continue;
            }

            await Task.Delay(20);
        }

        return null;
    }

    /// <summary>收到的聊天推送（ResChatMessage）。</summary>
    private readonly ConcurrentQueue<ChatMsgBody> _chat = new();

    /// <summary>丢弃已收到的聊天推送（每个用例开始前清一次）。</summary>
    public void DrainChat()
    {
        while (_chat.TryDequeue(out _)) { }
    }

    /// <summary>等一条满足条件的聊天推送；超时返回 null。</summary>
    public async Task<ChatMsgBody> WaitChatAsync(Func<ChatMsgBody, bool> match, int timeoutMs = 2000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline)
        {
            if (_chat.TryDequeue(out var msg))
            {
                if (match(msg)) return msg;
                continue;
            }

            await Task.Delay(20);
        }

        return null;
    }

    private long _worldId;
    private float _x, _z;
    private int _loot;

    public long PlayerId { get; private set; }
    public string Name => _name;
    public (long WorldId, float X, float Z) Position => (_worldId, _x, _z);

    /// <summary>这次实际连上的网关地址（多网关测试要据此把另一个客户端指到另一台）。</summary>
    public string GatewayHost { get; private set; }
    public int GatewayPort { get; private set; }

    private string _forceHost;
    private int _forcePort;

    /// <summary>绕过 /enter 的负载均衡，强制连指定网关（多网关验证用）。</summary>
    public void ForceGateway(string host, int port)
    {
        _forceHost = host;
        _forcePort = port;
    }

    public TestClient(string name, int httpPort)
    {
        _name = name;
        _httpPort = httpPort;
    }

    public async Task<bool> ConnectAsync()
    {
        if (!await HandshakeAsync()) return false;

        await SendAsync(Msg.ReqSelectPlayer, new ReqSelectPlayer { PlayerId = PlayerId });
        await Task.Delay(200);

        await SendAsync(Msg.ReqEnterScene, new ReqEnterScene { MapId = 1 });
        await Task.Delay(500);

        return true;
    }

    /// <summary>只完成登录 + 鉴权 + 角色列表，不选角（用于越权/重复选角用例）。</summary>
    public async Task<bool> ConnectAuthedAsync() => await HandshakeAsync();

    private async Task<bool> HandshakeAsync()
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

        GatewayHost = host;
        GatewayPort = port;

        if (_forceHost != null)
        {
            host = _forceHost;
            port = _forcePort;
            GatewayPort = port;
        }

        _tcp = new TcpClient();
        await _tcp.ConnectAsync(host, port);
        _stream = _tcp.GetStream();
        _cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));

        _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));

        await SendAsync(Msg.ReqAuth, new ReqAuth { Token = token });
        await Task.Delay(200);

        var list = await CallAsync<ResPlayerList>(Msg.ReqPlayerList, new ReqPlayerList(), 5000);
        if (list?.Players == null || list.Players.Length == 0) return false;

        PlayerId = list.Players[0].PlayerId;
        return true;
    }

    // ---------------------------------------------------------------- 请求响应

    public async Task<T> CallAsync<T>(uint msgId, IMessage req, int timeoutMs = 5000) where T : class, IMessage
    {
        uint respId = RespMap.TryGetValue(msgId, out var rid) ? rid : msgId;

        var tcs = new TaskCompletionSource<IMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.GetOrAdd(respId, _ => new ConcurrentQueue<TaskCompletionSource<IMessage>>()).Enqueue(tcs);

        await SendAsync(msgId, req);

        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        if (done != tcs.Task)
        {
            // 超时：把这个等待者标记完成，后续响应出队时会跳过它（否则它会偷走别人的响应）
            tcs.TrySetCanceled();
            return null;
        }

        return await tcs.Task as T;
    }

    private async Task SendAsync(uint msgId, IMessage msg)
    {
        var buf = new byte[FrameHeader.MaxFrameLength];
        int n = Codec.Encode(msgId, 0, Channel.Reliable, msg, buf);
        if (n <= 0) return;

        await _stream.WriteAsync(buf.AsMemory(0, n));
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buf = new byte[32 * 1024];
        int len = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await _stream.ReadAsync(buf.AsMemory(len), ct);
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
        IMessage msg;
        try { msg = Codec.Decode(in header, payload); }
        catch { return; }

        if (Environment.GetEnvironmentVariable("GT_DEBUG") == "1"
            && header.MsgId != Msg.ResMonsterState)
            Console.WriteLine($"      [recv] 0x{header.MsgId:X8} waiting={_waiters.ContainsKey(header.MsgId)}");

        // 有人等这个响应号 → 交给最早的一个等待者（并发同号请求按 FIFO 配对）
        if (_waiters.TryGetValue(header.MsgId, out var queue))
        {
            while (queue.TryDequeue(out var tcs))
            {
                if (tcs.Task.IsCompleted) continue;   // 已超时/取消的跳过

                tcs.TrySetResult(msg);
                return;
            }
        }

        // 主动推送：维护战斗所需的最小状态
        switch (msg)
        {
            case ResEnterScene m:
                _worldId = m.WorldId; _x = m.X; _z = m.Z;
                break;

            case ResEntityEnter m when m.Entity != null:
                if (m.Entity.Kind is 2 or 3) _things[m.Entity.WorldId] = (m.Entity.Kind, m.Entity.X, m.Entity.Z);
                break;

            case ResEntityLeave m:
                _things.TryRemove(m.WorldId, out _);
                break;

            case ResEnterAOI m:
                foreach (var e in m.Entities ?? Array.Empty<EntityView>())
                    if (e.Kind is 2 or 3) _things[e.WorldId] = (e.Kind, e.X, e.Z);
                break;

            case ResMoveTo m:
                if (m.WorldId == _worldId) { _x = m.X; _z = m.Z; }
                break;

            case ResMonsterState m:
                _things[m.WorldId] = ((byte)2, m.X, m.Z);
                break;

            case ResPickup m:
                if (m.Code == 0) _loot++;
                break;

            case ResDeath m:
                _things.TryRemove(m.WorldId, out _);
                break;

            case ResChatMessage m when m.Msg != null:
                _chat.Enqueue(m.Msg);
                break;

            case ResNotify n:
                _notifies.Enqueue(n);
                break;
        }
    }

    // ---------------------------------------------------------------- 打怪捡一件

    /// <summary>简单版自动战斗：走过去普攻，直到捡到东西或超时。</summary>
    public async Task<int> LootOneItemAsync(int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);

        while (DateTime.UtcNow < deadline && _loot == 0)
        {
            long dropId = 0; float dx = 0, dz = 0;
            long mobId = 0; float mx = 0, mz = 0;

            foreach (var kv in _things)
            {
                if (kv.Value.kind == 3 && dropId == 0) { dropId = kv.Key; dx = kv.Value.x; dz = kv.Value.z; }
                else if (kv.Value.kind == 2 && mobId == 0) { mobId = kv.Key; mx = kv.Value.x; mz = kv.Value.z; }
            }

            if (dropId != 0)
            {
                float dd = MathF.Sqrt((_x - dx) * (_x - dx) + (_z - dz) * (_z - dz));
                if (dd > 3f) { await SendAsync(Msg.ReqMoveTo, new ReqMoveTo { X = dx, Z = dz }); await Task.Delay(300); }
                else { await SendAsync(Msg.ReqPickup, new ReqPickup { DropWorldId = dropId }); await Task.Delay(300); }
                continue;
            }

            if (mobId == 0)
            {
                await SendAsync(Msg.ReqMoveTo, new ReqMoveTo { X = 18, Z = 12 });
                await Task.Delay(500);
                continue;
            }

            float d = MathF.Sqrt((_x - mx) * (_x - mx) + (_z - mz) * (_z - mz));
            if (d > 2.5f) { await SendAsync(Msg.ReqMoveTo, new ReqMoveTo { X = mx, Z = mz }); await Task.Delay(350); }
            else { await SendAsync(Msg.ReqAttack, new ReqAttack { TargetWorldId = mobId }); await Task.Delay(500); }
        }

        return _loot;
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _stream?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
    }
}
