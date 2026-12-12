# Mmo 真实请求跟读清单

> 基线为 2026-12-12 的 `ea960ab`。从 [GlobalTest.Main](../Mmo/tools/GlobalTest/Program.cs#L74) 和 [Mmo.Bot](../Mmo/src/Mmo.Bot/Program.cs#L80) 的真实发包代码反查服务端。清单覆盖 15 种服务。下文的预期来自源码和测试断言，本次没有向数据库写入测试数据，也没有采集运行时抓包。

## 先选一条路线

**第一遍先看八组，覆盖全部 15 个服务。** 下表是阅读捷径。实际运行 GlobalTest 时，保留原来的初始化、领款、选对手等步骤。后面的详细清单按程序的执行顺序排列。

| 完成 | 目标与详细编号 | 从哪条请求切入 | 这一站新增的服务 | 在哪里停下来核对 |
|---|---|---|---|---|
| [ ] | 登录进图 A00～A08 | /login → /enter → ReqAuth → ReqPlayerList → ReqSelectPlayer → ReqEnterScene | Login、Gateway、Base、Line、Scene | 角色 ID、SceneKey 和 WorldId 各从哪里来 |
| [ ] | 公会和聊天 B01～B05、C01 | ReqGuildCreate → ReqGuildJoin → ReqGuildApprove → ReqChatSend | Center、Chat | B 是否真的收到消息，公会成员有没有同步 |
| [ ] | 邮件 D03～D06 | ReqMailSend → ReqMailList → ReqMailClaim | Trade | 有附件和无附件的领取在哪一行分开 |
| [ ] | 商城 E01～E03、W01～W03 | ReqShopBuy → AddCoin / AddItem → DataWriteBatch | Shop、Data | 物品、余额、订单分别何时写库 |
| [ ] | 活动 E05～E07 | ReqSignIn → 再签到 | Activity | 当天标记、奖励和重复领取结果 |
| [ ] | 时装 F01～F04 | ReqLifeUnlock → ReqLifeEquip | Life | 解锁券从哪扣，穿戴状态存在哪 |
| [ ] | 竞技场和副本 G01～G05 | ReqArenaChallenge → ReqDungeonEnter → ReqDungeonSettle | Battle、Dungeon | 属性快照、次数、结算与奖励 |
| [ ] | 家园 H01～H03 | ReqHomePlace → ReqHomeVisit | Home | 请求者是 B，向 Base 查的是 A |

第二遍建议跟 [Bot.CombatLoopAsync](../Mmo/src/Mmo.Bot/Program.cs#L210) 的 S01～S05，补齐实时移动、施法、拾取和下行。第三遍看 I01～I07 和 Z01，跟进并发购买、竞价、定时到期与断线清理。

### 如何使用链接

- 详细表里的 **Req 链接跳到客户端发包处**，路由链接跳到 Gateway 的配置行，服务链接以“服务名.RPC 方法”标注，跳到处理函数或注册处。例如 Shop.ShopBuy 对应 HandleBuyAsync。末尾 X 组单独列出两个客户端没有直接发送的协议。行号使用 `#L行号`，若编辑器未跳行，可按方法名或消息号搜索。
- 请求参数用 C# 字段简写。A、B、C 是不同测试角色，A.id 代表 a.PlayerId。gid、MailId、AuctionId、InstanceId 必须沿用前一步结果。Tid 是配置编号，InstanceId 是背包实物编号，WorldId 是地图实体编号。它们不能互换。
- 只有登录的两步是 HTTP JSON。玩家的 Req 消息走 TCP 帧和 Protobuf，见 [SendAsync](../Mmo/tools/GlobalTest/Program.cs#L1599) 和 [消息注册表](../Mmo/src/Mmo.Shared/Protocol/Codec.cs)。最后一列写的是 **Msg 响应号**。多个号可以共用一个 C# 类型，例如 ResGuildCreate 和 ResGuildJoin 都可以解成 ResGuild。
- 标为“内部”的步骤由前面的请求、后台任务或定时器触发。无需自行给 Line、Data 发送玩家协议。看业务结果时核对 payload 的 Code，外层 RPC Code 为 0 只说明有正常答复。

### 可选的本地复现

仅在独立测试环境使用。完整测试会创建账号、改背包和数据库、消耗日限次数、发送聊天公告。确认测试库已完成 [SQL 初始化与迁移](../Mmo/sql)，环境连接配置指向测试依赖。下面命令从仓库根目录开始，假设没有重复启动服务。已有测试栈可以直接运行对应的客户端。

```powershell
Set-Location -LiteralPath .\Mmo
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
dotnet build .\Mmo.sln -c Debug
$env:MMO_DEBUG = '1'
.\scripts\dev-stack.ps1 -Tag walk
Remove-Item -LiteralPath Env:MMO_DEBUG

# 先附加调试器到需要观察的服务，再单独运行两套客户端
dotnet run --project .\tools\GlobalTest -c Debug --no-build -- 8080 7206
dotnet run --project .\src\Mmo.Bot -c Debug --no-build -- 8080 walk_bot 500 90 120 combat
```

[调试物品路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L131) 在网关启动时读取 MMO_DEBUG。这里为 Life 和拍卖测试准备道具，普通业务请求不依赖这项开关。清除当前终端变量不会关闭已经启动的调试路由，测试完毕应关闭这套测试实例。跨网关分发可另用脚本的 `-Dual` 参数并在运行 GlobalTest 前设置 `$env:MMO_GT_SPLIT='1'`。默认单网关即可走主线。

[GlobalTest.ConnectAsync](../Mmo/tools/GlobalTest/Program.cs#L1529) 对鉴权、选角和进图采用发送后短暂等待，返回 true 不能证明已经收到成功的 ResEnterScene。普通 [CallAsync](../Mmo/tools/GlobalTest/Program.cs#L1579) 默认只等 5 秒，网关通用 RPC 默认等 3 秒。调试时优先用记录点或条件断点，避免长时间停住一个进程让其他进程超时。每次只跟一条消息，先记下控制台打印的 A、B 玩家 ID。

## 公共断点只设一次

| 位置 | 跟读路线 | 推荐记录 |
|---|---|---|
| Gateway 收包 | [ParseFrames](../Mmo/src/Mmo.Server.Gateway/Net/TcpServer.cs#L320) → [OnFrame](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L92) → [DrainAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L210) → [DispatchAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L130) | 在 DispatchAsync 用 `msgId == Msg.ReqShopBuy` 过滤。记录 session.PlayerId 和 session.State |
| 通用转发 | [HandleGlobalAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L142) → [RpcClient.CallAsync](../Mmo/src/Mmo.Shared/Rpc/RpcClient.cs#L122) | 看 route.Service、route.Method、opId。鉴权、进图、玩家资料和战斗等有专门分支 |
| 目标进程 | [RpcServer.Dispatch](../Mmo/src/Mmo.Shared/Rpc/RpcProtocol.cs#L509) → [OrderedLanes.Post](../Mmo/src/Mmo.Shared/Concurrency/OrderedLanes.cs#L75) → [DrainAsync](../Mmo/src/Mmo.Shared/Concurrency/OrderedLanes.cs#L112) → [ExecuteAsync](../Mmo/src/Mmo.Shared/Rpc/RpcProtocol.cs#L520) | 例如 `req.Method == (int)RpcMethod.ShopBuy`。记 req.OpId、req.RequestId、req.OneWay 和车道键。每跳的请求号可能变化 |
| 共享状态 | Center、Chat、Trade 再经 [SingleThreadActor.RunAsync](../Mmo/src/Mmo.Server.Global/SingleThreadActor.cs#L45) → [Loop](../Mmo/src/Mmo.Server.Global/SingleThreadActor.cs#L87) | 在状态委托里面看线程名。离开委托后再看谁等待数据库或 Base |
| 返回客户端 | [网关解码并入队](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L181) → [SendLoopAsync](../Mmo/src/Mmo.Server.Gateway/Net/TcpServer.cs#L197) → [TestClient.ReceiveLoopAsync](../Mmo/tools/GlobalTest/Program.cs#L1608) | 响应由 [RespMap](../Mmo/tools/GlobalTest/Program.cs#L1383) 匹配。通知和广播看 [WaitNotifyAsync](../Mmo/tools/GlobalTest/Program.cs#L1456)、[WaitChatAsync](../Mmo/tools/GlobalTest/Program.cs#L1484) |

## A　建立会话和地图归属

A、B 都执行这一组。选一个角色跟到底。第一次进图前先看 A00，确认地图线已经注册。

| 编号 | 真实输入 | 依次看的代码 | 记下结果 |
|---|---|---|---|
| A00 | 内部 LineRegister，默认地图 1 线 0 和地图 2 线 0 | [SceneHost 注册循环](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L166) → [LineRegister](../Mmo/src/Mmo.Server.Global/LineService.cs#L68) | 约每 2 秒更新 SceneKey、人数、容量、地址。第一次进图失败先查这里 |
| A01 | [POST /login](../Mmo/src/Mmo.Bot/Program.cs#L97) `{"name":"walk_bot"}` | [Login.RouteAsync](../Mmo/src/Mmo.Server.Core/Http/LoginHttpServer.cs#L131) → GetOrCreateAccountAsync → Issue | 保存 accountId、token |
| A02 | [POST /enter](../Mmo/src/Mmo.Bot/Program.cs#L108) 携带上一步 token | [校验令牌](../Mmo/src/Mmo.Server.Core/Http/LoginHttpServer.cs#L157) → [PickGateway](../Mmo/src/Mmo.Server.LoginHost/Program.cs#L107) | 用返回的 host、port 建 TCP 连接 |
| A03 | [ReqAuth](../Mmo/tools/GlobalTest/Program.cs#L1561) Token | [Gateway.HandleAuth](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L237) | ResAuth，核对会话账号 |
| A04 | [ReqPlayerList](../Mmo/tools/GlobalTest/Program.cs#L1564) 空消息 | [HandlePlayerListAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L286) → [Base.PlayerList](../Mmo/src/Mmo.Server.Base/Program.cs#L127) → [GetPlayerListAsync](../Mmo/src/Mmo.Server.Core/Base/BaseService.cs#L68) | ResPlayerList，取 Players[0].PlayerId |
| A05 | [ReqSelectPlayer](../Mmo/tools/GlobalTest/Program.cs#L1568) PlayerId | [HandleSelectPlayerAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L310) → [Base.SelectPlayer](../Mmo/src/Mmo.Server.Base/Program.cs#L134) → [归属判断](../Mmo/src/Mmo.Server.Core/Base/BaseService.cs#L107) → BindPlayer | ResSelectPlayer。看 [ChatRoute 和 FriendOnline](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L351) 怎样告知 Chat、Center |
| A06 | [ReqEnterScene](../Mmo/tools/GlobalTest/Program.cs#L1571) MapId=1 | [HandleEnterSceneAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L363) → [Base.GetSpatial](../Mmo/src/Mmo.Server.Base/Program.cs#L149) → [LineAssign](../Mmo/src/Mmo.Server.Global/LineService.cs#L105) → [Scene.EnterScene](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L278) | 检查分线结果和 session.SceneKey。继续往下跟 A07、A08 |
| A07 | 内部 PlayerEnter，带快照和完成信号 | [EnterSceneAsync](../Mmo/src/Mmo.Server.Scene/SceneService.cs#L32) → [Pump 和 Tick](../Mmo/src/Mmo.Core/Actor/SceneScheduler.cs#L148) → [WorldScene.HandleEnter](../Mmo/src/Mmo.Server.Scene/WorldScene.cs#L188) | looper 创建实体、建立视野，完成等待。ResEnterScene 给出 WorldId |
| A08 | 内部 GatewayPush，首帧 ResEnterAOI | [场景首帧](../Mmo/src/Mmo.Server.Scene/WorldScene.cs#L264) → [SendBatchAsync](../Mmo/src/Mmo.Server.Scene/SceneDownlink.cs#L1437) → [GatewayPushServer](../Mmo/src/Mmo.Server.Gateway/Rpc/GatewayPushServer.cs#L38) → [PushRaw](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L673) | 观察 Entering、EnterBuffer。首帧和 RPC 响应走两条路径，谁先到网关由实际时序决定 |

## B　公会、好友和跨玩家通知

进入 [TestGuild](../Mmo/tools/GlobalTest/Program.cs#L135) 和 [TestFriend](../Mmo/tools/GlobalTest/Program.cs#L221)。下表把同一协议的多次调用合在一行。公会申请使用 GuildJoin 消息号，但 RPC 方法叫 GuildApply。

| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| B01 | [ReqGuildCreate](../Mmo/tools/GlobalTest/Program.cs#L139) A，Name=测试公会＋时间戳 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L55) → [Center.GuildCreate](../Mmo/src/Mmo.Server.Global/CenterService.cs#L438) | `ResGuildCreate` 记返回的 GuildId 为 gid |
| B02 | [ReqGuildInfo](../Mmo/tools/GlobalTest/Program.cs#L145) A，GuildId=gid | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L58) → [Center.GuildInfo](../Mmo/src/Mmo.Server.Global/CenterService.cs#L781) | `ResGuildInfo` 比较申请前、审批前、审批后的成员列表 |
| B03 | [ReqGuildJoin](../Mmo/tools/GlobalTest/Program.cs#L149) B，GuildId=gid | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L56) → [Center.GuildApply](../Mmo/src/Mmo.Server.Global/CenterService.cs#L489) | `ResGuildJoin` B 先进入申请列表，名字由网关填写 |
| B04 | [ReqGuildApplyList](../Mmo/tools/GlobalTest/Program.cs#L155) A，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L60) → [Center.GuildApplyList](../Mmo/src/Mmo.Server.Global/CenterService.cs#L590) | `ResGuildApplyList` 查 B 的申请 |
| B05 | [ReqGuildApprove](../Mmo/tools/GlobalTest/Program.cs#L160) A，PlayerId=B.id，Accept=true | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L59) → [Center.GuildApprove](../Mmo/src/Mmo.Server.Global/CenterService.cs#L532) | `ResGuildApprove` 检查成员索引和向 Chat 发起的公会同步 |
| B06 | [ReqGuildSetNotice](../Mmo/tools/GlobalTest/Program.cs#L180) A，Content=今晚八点集合 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L63) → [Center.GuildSetNotice](../Mmo/src/Mmo.Server.Global/CenterService.cs#L709) | `ResGuildSetNotice` 再读 GuildInfo 核对公告 |
| B07 | [ReqGuildSetPosition](../Mmo/tools/GlobalTest/Program.cs#L188) A，TargetPid=B.id，Position=1 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L62) → [Center.GuildSetPosition](../Mmo/src/Mmo.Server.Global/CenterService.cs#L656) | `ResGuildSetPosition` 检查职位变化及设置自己的失败分支 |
| B08 | [ReqGuildKick](../Mmo/tools/GlobalTest/Program.cs#L205) A，TargetPid=B.id | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L61) → [Center.GuildKick](../Mmo/src/Mmo.Server.Global/CenterService.cs#L616) | `ResGuildKick` B 移出公会。后续公会聊天前需重新加入 |
| B09 | [ReqFriendAdd](../Mmo/tools/GlobalTest/Program.cs#L226) A，TargetPid=B.id | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L45) → [Center.FriendAdd](../Mmo/src/Mmo.Server.Global/CenterService.cs#L848) | `ResFriendAdd` 进入 FriendApplyAsync，B 收到 FriendApply 通知 |
| B10 | [ReqFriendList](../Mmo/tools/GlobalTest/Program.cs#L229) A，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L52) → [Center.FriendList](../Mmo/src/Mmo.Server.Global/CenterService.cs#L970) | `ResFriendList` 批准前无 B，之后双向可见。关注批量补资料 |
| B11 | [ReqFriendApplyList](../Mmo/tools/GlobalTest/Program.cs#L238) B，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L47) → [Center.FriendApplyList](../Mmo/src/Mmo.Server.Global/CenterService.cs#L933) | `ResFriendApplyList` 检查申请人 A |
| B12 | [ReqFriendApprove](../Mmo/tools/GlobalTest/Program.cs#L243) B，TargetPid=A.id，Accept=true | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L46) → [Center.FriendApprove](../Mmo/src/Mmo.Server.Global/CenterService.cs#L896) | `ResFriendApprove` A 收到 FriendAccepted，双方重新拉列表 |
| B13 | [ReqFriendRemove](../Mmo/tools/GlobalTest/Program.cs#L277) A，TargetPid=B.id | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L51) → [Center.FriendRemove](../Mmo/src/Mmo.Server.Global/CenterService.cs#L953) | `ResFriendRemove` 核对双方索引。测试随后重新申请、拒绝、再通过 |
| B14 | [ReqFriendRemark](../Mmo/tools/GlobalTest/Program.cs#L296) A，TargetPid=B.id，Remark=老战友 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L48) → [Center.FriendRemark](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1031) | `ResFriendRemark` 备注只应在 A 的视角出现 |
| B15 | [ReqFriendBlock](../Mmo/tools/GlobalTest/Program.cs#L311) B，TargetPid=A.id，Block=true | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L49) → [Center.FriendBlock](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1060) | `ResFriendBlock` 测试先移除好友，屏蔽后再发申请应失败 |
| B16 | [ReqFriendBlockList](../Mmo/tools/GlobalTest/Program.cs#L320) B，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L50) → [Center.FriendBlockList](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1095) | `ResFriendBlockList` 核对名单，后续 Block=false 解除 |

**多看一步。** 在 [Center.RunStateAsync](../Mmo/src/Mmo.Server.Global/CenterService.cs#L250) 观察状态委托返回的 io 列表。再到 [PushGuildSyncAsync](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1237) 和 [ChatGuildSync](../Mmo/src/Mmo.Server.Global/ChatService.cs#L194) 看成员名单如何跨进程。

## C　四种聊天范围和一条并行查资料请求

从 [TestChat](../Mmo/tools/GlobalTest/Program.cs#L337) 进入。每次发送同时跟发送者的 ResChatSend 和接收者的 ResChatMessage。

| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| C01 | [ReqChatSend](../Mmo/tools/GlobalTest/Program.cs#L348) A，World，ClientMsgId=1001，Content=text | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L39) → [Chat.ChatSend](../Mmo/src/Mmo.Server.Global/ChatService.cs#L437) | `ResChatSend` 记 ServerMsgId，B 用 WaitChatAsync 核对正文 |
| C02 | [ReqChatHistory](../Mmo/tools/GlobalTest/Program.cs#L366) B，World，Count=20 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L40) → [Chat.ChatHistory](../Mmo/src/Mmo.Server.Global/ChatService.cs#L764) | `ResChatHistory` 在 Lines 中找刚发出的消息 |
| C03 | [ReqChatSend](../Mmo/tools/GlobalTest/Program.cs#L380) A，用相同 ClientMsgId=1003 重发 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L39) → [Chat.ChatSend](../Mmo/src/Mmo.Server.Global/ChatService.cs#L437) | `ResChatSend` 查去重窗口、返回的 ServerMsgId 和实际投递次数 |
| C04 | [ReqChatSend](../Mmo/tools/GlobalTest/Program.cs#L395) A，Private，TargetPid=B.id，ClientMsgId=1004 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L39) → [Chat.ChatSend](../Mmo/src/Mmo.Server.Global/ChatService.cs#L437) | `ResChatSend` 按目标网关定向发送。B 查私聊历史时 ScopeId=A.id |
| C05 | [ReqChatSend](../Mmo/tools/GlobalTest/Program.cs#L429) A，Guild，ClientMsgId=1006 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L39) → [Chat.ChatSend](../Mmo/src/Mmo.Server.Global/ChatService.cs#L437) | `ResChatSend` 先执行第 418～419 行的重新入会和批准，再看公会接收者 |
| C06 | [ReqChatSend](../Mmo/tools/GlobalTest/Program.cs#L441) A，Scene，ClientMsgId=1007 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L39) → [Chat.ChatSend](../Mmo/src/Mmo.Server.Global/ChatService.cs#L437) | `ResChatSend` 按 SceneKey 过滤，A、B 要在同一条地图线 |

**C07**　B 发 [ReqPlayerProfile](../Mmo/tools/GlobalTest/Program.cs#L455)，TargetPid=A.id。在 [HandlePlayerProfileAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.Chat.cs#L269) 看 Gateway 同时调用 [Base.PlayerProfile](../Mmo/src/Mmo.Server.Base/Program.cs#L303) 和 [Center.GuildOfPlayer](../Mmo/src/Mmo.Server.Global/CenterService.cs#L188)，再用 Task.WhenAll 汇合为 ResPlayerProfile。比较这两次调用的 OpId 和普通全局转发的 OpId。

| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| C08 | [ReqChatBlock](../Mmo/tools/GlobalTest/Program.cs#L536) B，TargetPid=A.id，Block=true | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L41) → [Chat.ChatBlock](../Mmo/src/Mmo.Server.Global/ChatService.cs#L210) | `ResChatBlock` 看私聊受限与随后解除屏蔽。和 B15 的好友屏蔽分开 |
| C09 | [ReqChatBlockList](../Mmo/tools/GlobalTest/Program.cs#L539) B，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L42) → [Chat.ChatBlockList](../Mmo/src/Mmo.Server.Global/ChatService.cs#L242) | `ResChatBlockList` 核对聊天屏蔽名单 |

**C10　内部投递与治理。** 在 [PlanSend](../Mmo/src/Mmo.Server.Global/ChatService.cs#L486) 看频道、历史和目标。接着跟 [ChatEgress](../Mmo/src/Mmo.Server.Global/ChatSupport.cs#L468)。世界、场景走 ChatBroadcast → [网关 Fanout](../Mmo/src/Mmo.Server.Gateway/GatewayService.Chat.cs#L99)，私聊、公会走 [GatewayPush](../Mmo/src/Mmo.Server.Global/ChatSupport.cs#L562)。另有 [ChatMute](../Mmo/tools/GlobalTest/Program.cs#L511) 与 [ChatAnnounce](../Mmo/tools/GlobalTest/Program.cs#L570) 测试，直接走 Chat RPC，在 [Chat 注册处](../Mmo/src/Mmo.Server.Global/ChatService.cs#L202) 跟读，跳过玩家网关。

## D　排行、邮件和队伍


| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| D01 | [ReqRankTop](../Mmo/tools/GlobalTest/Program.cs#L610) A，Type=1，Count=10 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L74) → [Center.RankTop](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1120) | `ResRankTop` 再比较 Type=2、9 的数据来源和结果 |
| D02 | [ReqRankMyRank](../Mmo/tools/GlobalTest/Program.cs#L622) A，Type=1 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L75) → [Center.RankMyRank](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1138) | `ResRankMyRank` 看本人名次，比较榜单有记录与无记录的路径 |
| D03 | [ReqMailSend](../Mmo/tools/GlobalTest/Program.cs#L638) A，ToPid=B.id，Title、Content，Coin=0 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L120) → [Trade.MailSend](../Mmo/src/Mmo.Server.Global/TradeService.cs#L686) | `ResMailSend` 记录 MailId。第一封是无附件邮件 |
| D04 | [ReqMailList](../Mmo/tools/GlobalTest/Program.cs#L648) B，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L119) → [Trade.MailList](../Mmo/src/Mmo.Server.Global/TradeService.cs#L662) | `ResMailList` 按 MailId 找到该封信 |
| D05 | [ReqMailClaim](../Mmo/tools/GlobalTest/Program.cs#L653) B，MailId | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L121) → [Trade.MailClaim](../Mmo/src/Mmo.Server.Global/TradeService.cs#L713) | `ResMailClaim` 首次领取成功，重复领取被拒。无附件时 GrantRewardAsync 直接返回 |
| D06 | [ReqMailClaimAll](../Mmo/tools/GlobalTest/Program.cs#L666) B，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L122) → [Trade.MailClaimAll](../Mmo/src/Mmo.Server.Global/TradeService.cs#L761) | `ResMailClaimAll` 先看第 663～664 行的两封带附件测试邮件。观察 Base.GrantReward |
| D07 | [ReqTeamCreate](../Mmo/tools/GlobalTest/Program.cs#L685) A，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L66) → [Center.TeamCreate](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1321) | `ResTeamCreate` 建立队伍，重复创建进入拒绝分支 |
| D08 | [ReqTeamInvite](../Mmo/tools/GlobalTest/Program.cs#L695) A，TargetPid=B.id | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L67) → [Center.TeamInvite](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1336) | `ResTeamInvite` 先对照第 692 行的无权限调用，再看 B 加入 |
| D09 | [ReqTeamInfo](../Mmo/tools/GlobalTest/Program.cs#L699) B，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L70) → [Center.TeamInfo](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1406) | `ResTeamInfo` 核对成员和队长，观察资料补全 |
| D10 | [ReqTeamSetLeader](../Mmo/tools/GlobalTest/Program.cs#L707) A，TargetPid=B.id | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L71) → [Center.TeamSetLeader](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1391) | `ResTeamSetLeader` 队长转给 B |
| D11 | [ReqTeamKick](../Mmo/tools/GlobalTest/Program.cs#L711) B，TargetPid=A.id | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L69) → [Center.TeamKick](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1375) | `ResTeamKick` A 再查队伍信息 |
| D12 | [ReqTeamLeave](../Mmo/tools/GlobalTest/Program.cs#L718) B，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L68) → [Center.TeamLeave](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1354) | `ResTeamLeave` 最后一人退出，观察队伍索引清理 |

邮件发奖的关键断点是 [Trade.GrantRewardAsync](../Mmo/src/Mmo.Server.Global/TradeService.cs#L829) → [Base.GrantReward](../Mmo/src/Mmo.Server.Base/Program.cs#L345) → 再进入 trade-state 标记领取。只跟第一封空邮件会错过 Base 这一跳。

## E　商城、背包、强化和活动

先跟 [TestShop 的资金准备](../Mmo/tools/GlobalTest/Program.cs#L730)，确认 A 有足够的测试金币。[商品配置](../Mmo/Configs/shop.json)中 5004 每份 300 金币，每天限购 2 份。E02 是最适合第一次完整单步跟读的请求。

| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| E01 | [ReqShopList](../Mmo/tools/GlobalTest/Program.cs#L739) A，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L91) → [Shop.ShopList](../Mmo/src/Mmo.Server.ShopHost/ShopService.cs#L65) | `ResShopList` 取 Tid=5004 的 DailyLimit 和 BoughtToday |
| E02 | [ReqShopBuy](../Mmo/tools/GlobalTest/Program.cs#L744) A，Tid=5004，Num=1 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L92) → [Shop.ShopBuy](../Mmo/src/Mmo.Server.ShopHost/ShopService.cs#L83) | `ResShopBuy` 第 1、2 次成功，第 3 次触发限购。成功时 Cost=300，沿 W01～W03 追踪写库 |
| E03 | [ReqPullBackpack](../Mmo/tools/GlobalTest/Program.cs#L748) A，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L85) → [Base.Backpack](../Mmo/src/Mmo.Server.Base/Program.cs#L178) | `ResBackpack` 检查 Coin 和 Items，取 Tid=5004 的 InstanceId |
| E04 | [ReqEquipStrengthen](../Mmo/tools/GlobalTest/Program.cs#L770) A，InstanceId=上一步实物编号 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L93) → [Base.EquipStrengthen](../Mmo/src/Mmo.Server.Base/Program.cs#L394) | `ResEquipStrengthen` 同一件连续强化两次，再查背包对照 Strengthen 和余额 |
| E05 | [ReqActivityList](../Mmo/tools/GlobalTest/Program.cs#L788) A，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L97) → [Activity.ActivityList](../Mmo/src/Mmo.Server.ActivityHost/ActivityService.cs#L145) | `ResActivityList` 核对签到和每日首登的状态 |
| E06 | [ReqSignIn](../Mmo/tools/GlobalTest/Program.cs#L797) A，空，连续两次 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L95) → [Activity.SignIn](../Mmo/src/Mmo.Server.ActivityHost/ActivityService.cs#L69) | `ResSignIn` 首次预期 200 金币和 1 个 5009。重复签到 RewardCoin=0 |
| E07 | [ReqDailyLogin](../Mmo/tools/GlobalTest/Program.cs#L808) A，空，连续两次 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L96) → [Activity.DailyLogin](../Mmo/src/Mmo.Server.ActivityHost/ActivityService.cs#L114) | `ResDailyLogin` 首次预期 100 金币。第二次 Granted=false |

### W　跟 E02 进入 Base 和 Data

| 编号 | 内部请求和断点 | 要验证的执行顺序 |
|---|---|---|
| W01 | [Shop 扣币](../Mmo/src/Mmo.Server.ShopHost/ShopService.cs#L118) → [Base.AddCoin](../Mmo/src/Mmo.Server.Base/Program.cs#L251) → [AssetService.AddCoin](../Mmo/src/Mmo.Server.Core/Base/AssetService.cs#L158) → [DataService.Enqueue](../Mmo/src/Mmo.Server.Data/DataService.cs#L220) | Delta=-300。普通路径先修改内存，再排入角色和流水变更。在 Base 的 [data-flusher](../Mmo/src/Mmo.Server.Data/DataService.cs#L301) 看 FlushOnce 何时取到这笔变更 |
| W02 | [Shop 发货](../Mmo/src/Mmo.Server.ShopHost/ShopService.cs#L139) → [Base.AddItem](../Mmo/src/Mmo.Server.Base/Program.cs#L237) → [AssetService.AddItem](../Mmo/src/Mmo.Server.Core/Base/AssetService.cs#L139) → [WriteUrgent](../Mmo/src/Mmo.Server.Data/DataService.cs#L271) | 在角色锁内同步写物品。比较这次的调用线程与 W01 的刷盘线程。当前 AddItem 没有检查 WriteUrgent 返回值 |
| W03 | 两条路径都到 [RemoteDataWriter.Write](../Mmo/src/Mmo.Server.Data/RemoteDataWriter.cs#L21) → [Data.HandleWriteBatch](../Mmo/src/Mmo.Server.DataHost/Program.cs#L88) → [MySqlDataWriter](../Mmo/src/Mmo.Server.Data/MySqlDataWriter.cs#L23) → [Commit](../Mmo/src/Mmo.Server.Data/MySqlDataWriter.cs#L145) | 条件断点用 `req.Method == (int)RpcMethod.DataWriteBatch`。OpId 为空，按批次内容找玩家。回到 [Shop.AddOrder](../Mmo/src/Mmo.Server.ShopHost/ShopService.cs#L169) 比较订单与两种资产写入的先后 |

W01 和 W02 的实际提交次序取决于后台取批时机。不要假定一次购买只触发一个 DataWriteBatch。E06、E07 另看 [GrantAsync](../Mmo/src/Mmo.Server.ActivityHost/ActivityService.cs#L149)，单向 PostAsync 失败时本版会尝试 UnmarkDaily。返回 true 只能说明本地发送完成，查背包才能继续验证到账。

## F　时装解锁、穿戴和选角回归


| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| F01 | [ReqLifeInfo](../Mmo/tools/GlobalTest/Program.cs#L826) A，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L100) → [Life.LifeInfo](../Mmo/src/Mmo.Server.LifeHost/LifeService.cs#L70) | `ResLifeInfo` 检查初始拥有与穿戴列表 |
| F02 | [ReqLifeUnlock](../Mmo/tools/GlobalTest/Program.cs#L832) A，Kind=1，ItemId=101 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L101) → [Life.LifeUnlock](../Mmo/src/Mmo.Server.LifeHost/LifeService.cs#L82) | `ResLifeUnlock` 第一次无券，核对缺少道具时的错误码 |
| F03 | [ReqDebugGrantItem](../Mmo/tools/GlobalTest/Program.cs#L836) A，测试专用 RpcAddItemReq，Tid=6001，Num=1 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L133) → [Base.AddItem](../Mmo/src/Mmo.Server.Base/Program.cs#L237) | `ResDebugGrantItem` 响应正文为 RpcAck。然后拉背包并重发 F02，核对券是否扣除 |
| F04 | [ReqLifeEquip](../Mmo/tools/GlobalTest/Program.cs#L856) A，Kind=1，ItemId=101 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L102) → [Life.LifeEquip](../Mmo/src/Mmo.Server.LifeHost/LifeService.cs#L206) | `ResLifeEquip` 核对穿戴结果。再比较未拥有的 102 和重复解锁 101 |

[第二次解锁](../Mmo/tools/GlobalTest/Program.cs#L845) 经过 [Life 查询背包和扣券](../Mmo/src/Mmo.Server.LifeHost/LifeService.cs#L108) → [Base.DestroyItem](../Mmo/src/Mmo.Server.Base/Program.cs#L217) → Life 写拥有记录。[配置](../Mmo/Configs/life.json)里 101 是时装 ID，6001 是券的 Tid，实际扣除用券的 InstanceId。

**F05**　接下来 [TestSecurity](../Mmo/tools/GlobalTest/Program.cs#L1008) 对 A05 做归属回归。预期不属于当前账号的角色返回 NoPermission，自己的角色可以正常选中。关注 [BaseService 对账号归属的判断](../Mmo/src/Mmo.Server.Core/Base/BaseService.cs#L115) 和 [网关绑定时机](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L320)。

## G　竞技场和副本


| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| G01 | [ReqArenaInfo](../Mmo/tools/GlobalTest/Program.cs#L882) B 先查，A 再查 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L105) → [Battle.ArenaInfo](../Mmo/src/Mmo.Server.BattleHost/BattleService.cs#L75) | `ResArenaInfo` 建立两人的积分记录。从 A 的 Opponents 选 B 或首个可用对手 |
| G02 | [ReqArenaChallenge](../Mmo/tools/GlobalTest/Program.cs#L893) A，TargetPid=选中的对手 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L106) → [Battle.ArenaChallenge](../Mmo/src/Mmo.Server.BattleHost/BattleService.cs#L112) | `ResArenaChallenge` 看 TryConsumeChallenge、两次 PlayerStats、胜负计算、ApplyResult、战报和发布排行。胜利才走金币奖励 |
| G03 | [ReqDungeonList](../Mmo/tools/GlobalTest/Program.cs#L926) A，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L109) → [Dungeon.DungeonList](../Mmo/src/Mmo.Server.DungeonHost/DungeonService.cs#L59) | `ResDungeonList` 记下 Id=1 的 UsedToday 和 Remaining |
| G04 | [ReqDungeonEnter](../Mmo/tools/GlobalTest/Program.cs#L940) A，DungeonId=1 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L110) → [Dungeon.DungeonEnter](../Mmo/src/Mmo.Server.DungeonHost/DungeonService.cs#L70) | `ResDungeonEnter` 等级满足时前两次进入返回 MapId=2，第三次超过日限。另有 Id=2 的等级检查 |
| G05 | [ReqDungeonSettle](../Mmo/tools/GlobalTest/Program.cs#L952) A，DungeonId=1 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L111) → [Dungeon.DungeonSettle](../Mmo/src/Mmo.Server.DungeonHost/DungeonService.cs#L121) | `ResDungeonSettle` 两次已入场对应两次成功，第三次拒绝。每次成功预期 500 金币和 1000 经验 |

竞技场看 [战力和战报](../Mmo/src/Mmo.Server.BattleHost/BattleService.cs#L125) 及 [胜场发奖](../Mmo/src/Mmo.Server.BattleHost/BattleService.cs#L238)。[TestDungeon](../Mmo/tools/GlobalTest/Program.cs#L922) 在 [副本配置](../Mmo/Configs/dungeons.json) 的次数范围内直接调用结算，没有发第二次 ReqEnterScene，也不创建独立副本场景。要看地图战斗请转 S 组。结算失败时沿 [TryUnsettle](../Mmo/src/Mmo.Server.DungeonHost/DungeonService.cs#L171) 看进度恢复范围。

## H　家园


| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| H01 | [ReqHomeInfo](../Mmo/tools/GlobalTest/Program.cs#L977) A，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L114) → [Home.HomeInfo](../Mmo/src/Mmo.Server.HomeHost/HomeService.cs#L58) | `ResHomeInfo` 记录家具、等级和经验基线 |
| H02 | [ReqHomePlace](../Mmo/tools/GlobalTest/Program.cs#L983) A，FurnitureId=1，X=1.5，Z=2.5 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L115) → [Home.HomePlace](../Mmo/src/Mmo.Server.HomeHost/HomeService.cs#L72) | `ResHomePlace` 再放 2 号家具，再把 1 号移到 (9,9)。比较首次摆放和移动的经验变化 |
| H03 | [ReqHomeVisit](../Mmo/tools/GlobalTest/Program.cs#L997) B，TargetPid=A.id | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L116) → [Home.HomeVisit](../Mmo/src/Mmo.Server.HomeHost/HomeService.cs#L104) | `ResHomeVisit` 按 A 的 ID 查布局与主人资料，核对 OwnerPid、OwnerName 和家具坐标 |

[家具配置](../Mmo/Configs/home.json) 里木桌给 100 经验，木椅给 50 经验。在 [HandleVisitAsync](../Mmo/src/Mmo.Server.HomeHost/HomeService.cs#L104) 比较进入 Home 的请求者 B 和传给 Base.PlayerStats 的目标 A。

## I　并发、拍卖、竞价与定时结算

[并发测试](../Mmo/tools/GlobalTest/Program.cs#L1209) 先于 [普通拍卖](../Mmo/tools/GlobalTest/Program.cs#L1270) 和 [竞价拍卖](../Mmo/tools/GlobalTest/Program.cs#L1030) 执行。竞价函数在文件中的定义位置更靠前，调用顺序以 Main 为准。

| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| I01 | [ReqShopBuy](../Mmo/tools/GlobalTest/Program.cs#L1220) A，Tid=5008，Num=1，发 10 次 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L92) → [Shop.ShopBuy](../Mmo/src/Mmo.Server.ShopHost/ShopService.cs#L83) | `ResShopBuy` 新角色同日预期只有 2 次成功。先看 Gateway 会话串行，再看 Shop 车道 |
| I02 | [ReqAuctionBuy](../Mmo/tools/GlobalTest/Program.cs#L1239) B，对同一个 AuctionId 发 5 次 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L80) → [Trade.AuctionBuy](../Mmo/src/Mmo.Server.Global/TradeService.cs#L586) | `ResAuctionBuy` 前置是 A 上架 111 金币的测试商品，断言只有一次成功 |
| I03 | [ReqAuctionSell](../Mmo/tools/GlobalTest/Program.cs#L1312) A，InstanceId=未穿戴的实物，Price=100 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L79) → [Trade.AuctionSell](../Mmo/src/Mmo.Server.Global/TradeService.cs#L303) | `ResAuctionSell` 跟 Base.EscrowItem 托管，记录 AuctionId，并重新拉背包 |
| I04 | [ReqAuctionList](../Mmo/tools/GlobalTest/Program.cs#L1328) B，Page=1，PageSize=50 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L78) → [Trade.AuctionList](../Mmo/src/Mmo.Server.Global/TradeService.cs#L271) | `ResAuctionList` 按上一步 AuctionId 找到上架项 |
| I05 | [ReqAuctionBuy](../Mmo/tools/GlobalTest/Program.cs#L1333) B，AuctionId=上一步编号 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L80) → [Trade.AuctionBuy](../Mmo/src/Mmo.Server.Global/TradeService.cs#L586) | `ResAuctionBuy` 再买应失败。检查双方成交邮件，再由 B 领取物品邮件并复查背包 |
| I06 | [ReqAuctionSell](../Mmo/tools/GlobalTest/Program.cs#L1058) A，另一件实物，Mode=1，Price=100，BuyoutPrice=500，DurationSeconds=30 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L79) → [Trade.AuctionSell](../Mmo/src/Mmo.Server.Global/TradeService.cs#L303) | `ResAuctionSell` 保存新 AuctionId。测试先准备 B 的竞价余额 |
| I07 | [ReqAuctionBid](../Mmo/tools/GlobalTest/Program.cs#L1089) B，Price=100，AuctionId=竞价编号 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L82) → [Trade.AuctionBid](../Mmo/src/Mmo.Server.Global/TradeService.cs#L447) | `ResAuctionBid` 比较低价、重复价和 500 买断。看冻结后再验价，最后核对 BoughtOut |

- **I08　定时结算。** [第二件拍品](../Mmo/tools/GlobalTest/Program.cs#L1114) 的起价为 200，期限 10 秒，B 出价后测试等待 16 秒。追 [PruneExpired](../Mmo/src/Mmo.Server.Global/TradeService.cs#L137) → trade-state → 邮件保存。此时没有新的客户端成交请求。
- **I09　前一位买家退款。** [第三件拍品](../Mmo/tools/GlobalTest/Program.cs#L1162) 由 B 先出 300，C 再出 315。跟 [冻结](../Mmo/src/Mmo.Server.Global/TradeService.cs#L554) → [二次验价](../Mmo/src/Mmo.Server.Global/TradeService.cs#L476) → [退前一位买家](../Mmo/src/Mmo.Server.Global/TradeService.cs#L537)。比较 B 出价前、冻结后、被超价后三次背包余额。
- **读断言时注意。** I01 和 I02 是一个客户端对同一连接并发提交，前面已有会话邮箱串行。I09 是不同玩家先后出价。这些用例没有覆盖多个玩家在不同网关同时竞价的全部时序。I05 的固定价成交和 I07 的竞价走不同函数，分别核对成交状态、资产、邮件，不能只看 Code。

## S　Bot 的真实场景包

运行 combat 模式的 Bot。先重复 A01～A08。之后的动作由距离、冷却和是否有掉落决定，以下是分支清单，单次运行未必命中每个分支。客户端通过场景下行接收结果，网关向场景发送这些操作时没有等待业务响应。

| 编号 | Bot 发包与条件 | Gateway → SceneHost → looper | 最终看什么 |
|---|---|---|---|
| S01 | [ReqHeartbeat](../Mmo/src/Mmo.Bot/Program.cs#L165) ClientTimeMs，每 10 秒 | [Gateway 本地处理](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L134) | ResHeartbeat.ServerTimeMs。和网关给 Scene 的 SceneTouch 分开 |
| S02 | [ReqMoveTo](../Mmo/src/Mmo.Bot/Program.cs#L255) X=mob.X，Z=mob.Z | [HandleMoveTo](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L559) → [FlushPendingMoveAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L619) → [MoveTo](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L318) → [HandleMove](../Mmo/src/Mmo.Server.Scene/WorldScene.cs#L312) → [StepMove](../Mmo/src/Mmo.Server.Scene/WorldScene.cs#L728) | [BroadcastPositions](../Mmo/src/Mmo.Server.Scene/WorldScene.cs#L944) 中自己看 ResMoveTo，观察者看聚合状态。跨格再看 [OnCellChanged](../Mmo/src/Mmo.Server.Scene/WorldScene.cs#L839) 的进出视野差集 |
| S03 | [ReqCast](../Mmo/src/Mmo.Bot/Program.cs#L262) SkillId=1001，TargetWorldId=mob.WorldId，Bot 在距离大于 6 且小于 24 时尝试 | [先刷移动再施法](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L524) → [CastSkill](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L326) → [HandleCastRequest](../Mmo/src/Mmo.Server.Scene/WorldScene.Combat.cs#L509) → [CompleteCast](../Mmo/src/Mmo.Server.Scene/WorldScene.Combat.cs#L701) | 先看 ResCast，读条结束后再看命中、打断或 ResCombatBatch。记录施法请求和真正结算的帧号 |
| S04 | [ReqAttack](../Mmo/src/Mmo.Bot/Program.cs#L274) TargetWorldId=mob.WorldId，Bot 接近到 2.2 以内 | [HandleAttackAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L538) → [MeleeAttack](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L334) → [HandleMeleeRequest](../Mmo/src/Mmo.Server.Scene/WorldScene.Combat.cs#L619) | 普攻也会发 ResCast。怪物死亡跟 [OnMonsterDied](../Mmo/src/Mmo.Server.Scene/WorldScene.Combat.cs#L897)、GrantExp、RollDrops |
| S05 | [ReqPickup](../Mmo/src/Mmo.Bot/Program.cs#L226) DropWorldId=drop.WorldId，附近有可见掉落才发送 | [HandlePickupAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L546) → [PickupDrop](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L342) → [HandlePickup](../Mmo/src/Mmo.Server.Scene/WorldScene.Combat.cs#L648) | ResPickup 与背包入账分开验证。注意传入掉落实体的 WorldId，不能填怪物 ID 或 Tid |

沿 S03～S05 分别追两条后台路径。

1. **发给客户端。** [FlushStates](../Mmo/src/Mmo.Server.Scene/SceneDownlink.cs#L799) 或 FlushCombat → [scene-downlink](../Mmo/src/Mmo.Server.Scene/SceneDownlink.cs#L1177) → [FlushBucket](../Mmo/src/Mmo.Server.Scene/SceneDownlink.cs#L1325) → A08 的反向推送路径。在 Bot 的 [ResCombatBatch](../Mmo/src/Mmo.Bot/Program.cs#L525) 处看实际战斗事件。
2. **改变角色资产。** [OnPlayerGainExp 和 OnPlayerGainItem](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L108) → [BaseEgress.WorkerAsync](../Mmo/src/Mmo.Server.SceneHost/BaseEgress.cs#L56) → [Base.GainExp](../Mmo/src/Mmo.Server.Base/Program.cs#L266) 或 W02。Bot 本身不主动拉背包，可在 Base 落断点核实同一个 pid 的物品和经验变化。

## Z　客户端退出后继续跟一段

**Z01　断开 TCP。** 客户端结束时留着服务端继续执行。跟 [Gateway.SweeperLoopAsync](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L763) → [Kick](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L794)。这里分出三条路径。

- [Scene.LeaveScene](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L310) → [WorldScene.HandleLeave](../Mmo/src/Mmo.Server.Scene/WorldScene.cs#L338) → [OnPlayerLeft](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L118) → [Base.SavePosition](../Mmo/src/Mmo.Server.Base/Program.cs#L227) → [Base.Offline](../Mmo/src/Mmo.Server.Base/Program.cs#L291)。
- Gateway 自己也调用 MarkOffline。比较两条路径实际到达 Base 的次序，不能预设全局只调用一次 Offline。
- 若没有新会话接管，Gateway 还会发 [ChatLeave](../Mmo/src/Mmo.Server.Global/ChatService.cs#L191) 和 [FriendOnline](../Mmo/src/Mmo.Server.Global/CenterService.cs#L229) 离线通知。复用同一个 Bot 名再次登录，可以核对角色 ID 和位置恢复。

## X　另外五个可读的客户端协议

对照 [MessageRegistry](../Mmo/src/Mmo.Shared/Protocol/Codec.cs) 的 70 种 Req 消息，两个客户端有 65 种的直接发包代码，包含测试专用的 ReqDebugGrantItem。以下 5 种只列协议结构和入口，请求名跳到注册处。仅运行上述两个程序时，不要等待这五个客户端发包断点。

| 编号 | 发送处和参数 | 网关 → 服务断点 | 响应消息号与检查项 |
|---|---|---|---|
| X01 | [ReqGuildLeave](../Mmo/src/Mmo.Shared/Protocol/Codec.cs#L165) 退会角色，空 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L57) → [Center.GuildLeave](../Mmo/src/Mmo.Server.Global/CenterService.cs#L730) | `ResGuildLeave` 查公会成员、角色索引和 Chat 同步 |
| X02 | [ReqAuctionCancel](../Mmo/src/Mmo.Shared/Protocol/Codec.cs#L208) 卖家，AuctionId=仍在售的拍品 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L81) → [Trade.AuctionCancel](../Mmo/src/Mmo.Server.Global/TradeService.cs#L634) | `ResAuctionCancel` 查取消状态和退回实物的邮件 |
| X03 | [ReqEquip](../Mmo/src/Mmo.Shared/Protocol/Codec.cs#L111) InstanceId=背包未穿戴的装备 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L86) → [Base.Equip](../Mmo/src/Mmo.Server.Base/Program.cs#L186) | `ResEquip` 核对属性和 InstanceId。当前回包未填 Slot，重新拉背包读取 EquipSlot |
| X04 | [ReqUnequip](../Mmo/src/Mmo.Shared/Protocol/Codec.cs#L113) Slot=已穿戴槽位 | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L87) → [Base.Unequip](../Mmo/src/Mmo.Server.Base/Program.cs#L207) | `ResUnequip` 重新查询背包，确认 EquipSlot |
| X05 | [ReqDestroyItem](../Mmo/src/Mmo.Shared/Protocol/Codec.cs#L115) InstanceId、Num | [路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L88) → [Base.DestroyItem](../Mmo/src/Mmo.Server.Base/Program.cs#L217) | `ResDestroyItem` F03 后的解锁流程会从 Life 内部调用相同 Base RPC，可在该处观察 |

## 一次请求的跟读记录

每走一组，记录“谁发、在哪排队、谁修改、谁回包、最终状态在哪里核对”。下表可以复制到调试笔记中。

| 编号 | 角色 / 业务编号 | 会话、车道、线程或帧号 | 状态修改点 | 客户端响应 / 推送 | 二次核对 |
|---|---|---|---|---|---|
| E02 示例 | A.id、Tid=5004 | Gateway 会话 → Shop 玩家车道 → Base 玩家车道 → Data 车道 0 | 扣币、加物品、写订单 | ResShopBuy | E03 的余额与实物、E01 的已购数、W03 的事务结果 |
| 待填 | | | | | |

线程与等待机制详见[十五个服务的设计与消息调度](十五个服务的设计与消息调度.md)。那份文档基于较早的 `43e62a4`。本清单以 `ea960ab` 为准，选角归属、签到失败回退及场景下行缓冲请看本版源码。
