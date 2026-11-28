# CSharpGameServer 架构评估：这套代码适合做 MMO 吗？

> 评估对象：`CSharpGameServer/`（源码）+ `GameOnline/`（分区交付部署包）
> 评估方式：静态通读全部业务/框架源码（约 2.4 万行，含 3rd 库），结合部署配置反推拓扑
> 代码规模：`src/` 下 199 个 .cs 文件，其中自研代码约 **1.3 万行**（Game 9.3k + Framework 3.5k），其余为 3rd（litjson / RVO2 / 2D 地图寻路 / CsvReader）

---

## 一、结论先行

**不适合直接用来做 MMO。它是一套"教学/演示级"的分布式游戏服务器骨架，方向正确但完成度大约在 20%~30%。**

三点判断：

1. **它的顶层骨架（网关 + 分区 + 多机器 + 多逻辑服实例）恰好是 MMO 的常见拓扑**，思路值得保留；
2. **但 MMO 真正吃重的三块——世界同步（AOI）、战斗实体、数据持久化——都还停留在 Demo 级别**，其中 AOI 存在一个"玩家跨格移动就让整张地图逻辑线程永久假死"的致命缺陷，内存与数据一致性上还有必然爆发的泄漏/丢档问题；
3. **代码里有大量"正式项目你自己写"的留白**（技能命中、怪物/NPC 实体、跨服、聊天、寻路实现、存档）。这说明作者本人的定位就是教学演示，用它当生产底座等于从 0 重建核心层。

**一句话**：可以当"网关模式 + 分区部署"的架构参考和学习材料，不能当 MMO 的生产底座。

---

## 二、项目实况（先澄清几个事实）

### 2.1 它是什么

- 作者署名为"博敏捷教育咨询有限公司 / Felix 老师"（见 `ExcelUtils.cs` 文件头），是课程配套工程。
- 代码中大量出现「正式项目可以通过 mapId 配置」「正式项目的时候，你自己去写」「这里可能有 Bug，要测试一下」——典型的教学工程写法。
- `ServerType.OpenWithMapWorld` 的注释写着"代表有 RPG, ARPG, **MMORPG**"，说明作者**本来就想覆盖 MMO 场景**，只是把它做成了骨架。

### 2.2 技术栈

| 项 | 选型 | 评价 |
|---|---|---|
| 运行时 | **.NET 5.0** | ⚠️ 已于 2022-05 EOL，无安全补丁 |
| 网络 | DotNetty 0.7.6（Netty 的 C# 移植） | ✅ 选型正确 |
| 序列化 | protobuf-net 3.2.30 | ✅ 选型正确 |
| 数据库 | MySQL + SqlSugarCore | ✅ 够用 |
| 缓存/排行 | Redis（StackExchange.Redis）+ 自研 MemoryCache 封装 | ⚠️ 用法有严重问题 |
| 日志 | NLog | ✅ |
| 地图/寻路 | RVO2（ORCA 避障）+ 自研 A* / 九宫格 | ⚠️ RVO 是成熟库，集成很浅 |

### 2.3 部署形态（从 `GameOnline/` 反推）

每个分区 = 5 台机器（进程），完全靠 `GameServer.dll.config` 的 `isGateway/isGameServer` 开关决定角色：

```
                ┌──────────────────────────────┐
   客户端 ──────▶│ Gateway (7080/7082/7090)     │  isGateway=true, isGameServer=false
   (TCP/WS/HTTP)│ 只做转发 + Session 路由       │  LogicServerInst 全部 enabled=0
                └───────┬──────┬──────┬────────┘
                        │      │      │   每个目标机器一条 TCP 长连接
          ┌─────────────┘      │      └─────────────┐
          ▼                    ▼                    ▼
   machine_10001        machine_10002        machine_30001 / 30002
   AuthAndSystem        GameServer            RPG2D / RVO
   (:7091)              (:7092)               (:7093 / :7094)
   → 登录/系统类         → 房间+主城+副本        → 2D 野外 / RVO 3D
                         (5 个逻辑实例)         (4 个 20002 实例 = 分线)
```

- 分区配置：`HttpServerZone.csv` 里 华南(6080)/华北(7080)/经典(8080)，`zone_hb`、`zone_hn` 就是其中两个的完整拷贝。
- 每条逻辑服实例（`LogicServerInst.csv`）= 一张地图 = 一个独立线程 = 20 FPS 循环。
- 客户端用 `ClientMachineIdConfig.csv` 把"入口 ID"映射到"机器 ID"，并把这个机器 ID 塞进消息头的 module 高 8 位（见 4.3）。

**这套拓扑本身是标准的 MMO 网关分区结构**，这点是加分项。

---

## 三、值得肯定的部分（如果要复用，保留这些）

1. **"一张地图/一个房间 = 一个 LogicServer 实例 = 单线程无锁世界"** 的思路。
   这与 Skynet、ET、Orleans 的 Actor/Scene 模型同构，是 MMO 世界服的正确方向——关键在于"如何调度线程"和"如何保证只有本线程能碰世界状态"，本作两点都做错了（见 4.1）。

2. **网关与逻辑服分离 + 配置化分区部署**：`GatewayConfig` / `LogicServerInst` / `HttpServerZone` 三张表把"入口、机器、实例、分区"解耦了，运维形态清晰。

3. **注解式消息路由**：`[MessageMeta(module, cmd)]` + `[RequestMapping]` + 反射构建 `module_cmd → CmdExecutor` 表，客户端服务端对接成本低，是业界常见做法。

4. **组件化实体**（`TransformComponent` / `AOIComponent` / `StatusComponent` …）+ 静态 `Init/Reset/Exit` 的模式，接近 ECS 的思路（虽然用 struct + 反射实现，见 4.4）。

5. **技能/Buff 时间轴配置化**（`TimeLine = Init|0.0|Calc|0.4|End|0.7`）：用配置表驱动技能阶段，思路正确，适合策划调参。

6. **九宫格 AOI 的方向正确**：`viewSize/3` 作格子边长、只遍历九宫格、进入/离开视野做增量 diff——这就是 MMO 的标准做法，只是实现有致命 Bug（见 4.2）。

---

## 四、问题清单（按对 MMO 的杀伤力排序）

### 4.1 【P0】线程模型：Actor 跨线程直调 + 队列非线程安全 + 线程静默死亡

这是整套代码最严重的结构性问题，比 AOI 的 Bug 更根本。

#### (1) 世界状态被外部线程直接改写（Actor 模型的名义 + 反 Actor 的实现）

`BaseLogicServer.EnterLogicServer()` 的注释已经自己承认了：

```csharp
// src/Framework/Core/task/BaseLogicServer.cs:120
// 多线程环境下调用EnterLogicServer / DoReconnectToGameInLogicServer
// 后续考虑线程安全的问题;
public abstract int EnterLogicServer(long playerId, int zid);
```

实际调用链是：

```
Netty IO 线程 → MessageDispatcher.OnClientMsg
  → TaskWorkerPool.AddTask          (5 个 Task 线程)
    → PlayerModule.HandlerReqEnterLogicServer
      → LogicServerFactory.GetLogciServer(...)
        → server.EnterLogicServer(playerId, zid)   ← 直接跑在 Task 线程上
          → GameWorld.PlayerEnterToWorld()          ← 改世界状态
          → RoomLogicServer: this.waitList[zid].Add(playerId); this.onlinePlayers++
```

与此同时，那个实例自己的逻辑线程正在 `MainLoop()` 里遍历同一个 `waitList`、`rooms`、`aoiBlocks`。
后果：`List/Dictionary` 并发读写 → 数据错乱、`InvalidOperationException`、偶发卡死，且**只在并发登录/切图时才复现**，是线上最难查的一类问题。

> 正确做法：所有跨实例动作一律投递到目标线程的邮箱（`LogicTask.PushEvent` 已有雏形），由本线程在帧内消费；`EnterLogicServer/ExitLogicServer` 必须是"发请求 + 等回调"，而不是同步直调。

#### (2) 线程池队列是无锁 `Queue<T>`

```csharp
// src/Framework/Core/task/TaskWorkerPool.cs:98 (LogicWorkerPool.cs:154 同)
public void AddTask(AbstractDistributeTask t) {
    int index = (int)(t.distributeKey % this.workerPool.Count);
    this.workerPool[index].taskQueue.Enqueue(t);   // ← Queue<T> 非线程安全
    this.workerPool[index].taskEvent.Set();
}
```

`AddTask` 由多个 Netty IO 线程并发调用，`Queue<T>.Enqueue` 无锁保护。高并发下会内部数组错乱/丢任务，甚至死循环。必须换 `ConcurrentQueue<T>` 或加锁。

> 附带：`AutoResetEvent(true)` 初始就有信号，`WaitOne` 会立刻返回一次；`Stop()` 里 `while (ActiveThreadCount > 0) { taskQueue.Clear(); ... Thread.Sleep(1000) }` 也是竞态写法。

#### (3) 每实例一线程，且用 `ThreadPool.QueueUserWorkItem` 跑长阻塞循环

```csharp
// src/Framework/Core/task/LogicWorkerPool.cs:85-90
var workerData = new LogicWorker();
this.workerPool.Add(workerData);
ThreadPool.QueueUserWorkItem(new WaitCallback(ThreadRun), workerData);  // ← 长驻阻塞循环
```

- 一个 `LogicServerInst` 一个**永久阻塞**的线程池工作项。线程池是按需扩容的（默认 ~1 个/秒），一旦 `LogicServerInst.csv` 里开几十上百个实例，启动会被拖到几十秒，且线程池饥饿会波及 `TaskWorkerPool` 与所有 `Task.Run`。
- 应当用 `new Thread()` 或专用调度器；MMO 的正确形态是**固定 N 个 Worker 线程 + M 个场景轮流调度（M >> N）**，而不是 M 个线程。

#### (4) 状态机是「20 FPS 定频 + Thread.Sleep」

```csharp
// src/Framework/Core/task/BaseLogicServer.cs:131-159
this.SetTargetFPS(20);                       // 50ms 一帧
if (nowMillis - lastFrameMillis < timePerFrame) Thread.Sleep(sleepTime);
```

- 20 FPS 的天花板意味着**任何操作的广播延迟下限就有 0~50ms**，叠加网络 RTT 后，MMO 手感会明显钝。
- `Sleep(50)` 的时间片精度还受系统时钟粒度影响（Windows 默认 15.6ms）。
- 帧预算完全没有度量：没有单帧耗时统计、没有超时告警、没有"本帧事件过多就顺延"的保护。

#### (5) 异常被吞掉 → 地图线程永久假死（**最危险的一条**）

```csharp
// src/Framework/Core/task/LogicWorkerPool.cs:95-105
private void ExceTask(AbstractDistributeTask task) {
    try { task.DoAction(); }                 // ← 里面是 MainLoop()，永不返回
    catch (Exception ex) { this.logger.Error(...); }
}
```

`MainLoop()` 里 `this.OnUpdate.Invoke(...)` **没有 try-catch**。任何一帧内的异常都会冲出 `MainLoop`，被 `ExceTask` 记一条日志后吞掉，`ThreadRun` 的 `while` 循环继续跑，但任务队列已空 → 该实例的线程**永远 WaitOne**。

结果：**这张地图上所有玩家彻底静止（移动、技能、Buff 全部停），但进程存活、端口正常、CPU 正常**，运维只能靠玩家投诉发现。这不是理论风险——4.2 的 AOI Bug 会稳定触发它。

#### (6) 心跳缺失

`Cmd` 枚举里没有任何 ping/heartbeat；TCP 管道没有 `IdleStateHandler`，也没有应用层保活。移动网络下 NAT 超时/半开连接会长期占着 Session 和实体，MMO 必须有。

---

### 4.2 【P0】AOI / 视野同步：只支持玩家、有必崩 Bug、广播 O(N) 重复编码

AOI 是 MMO 的心脏，这块基本不可用。

#### (1) 跨格移动必然抛 `InvalidOperationException`，并触发 4.1(5) 的线程假死

```csharp
// src/Game/LogicServer/World/AOI/NineGridAOIMgr.cs:438-453
private void OnNavSystemUpdate(float dt) {
    foreach (var block in this.aoiBlocks) {          // 遍历所有格子
        foreach (var e in block.players.Values) {    // ← 正在枚举这个 Dictionary
            if (e.uStatus.status == CharactorStatus.Run) {
                this.mapWrapper.OnNavUpdate(this, e, dt);
                this.OnGridChangedUpdate(e);          // ← 里面会 Remove 同一个 Dictionary
            }
        }
    }
}

// OnGridChangedUpdate 内部 :428-432
AOIBlock oldBlock = this.aoiBlocks[e.uAoi.blockX, e.uAoi.blockZ];
oldBlock.players.Remove(playerId);                    // ← 集合被修改
AOIBlock newBlock = this.aoiBlocks[blockX, blockZ];
newBlock.players.Add(playerId, e);
```

`oldBlock` 就是外层正在枚举的那个 `block`。玩家一旦跑出当前格子边界：`Remove` → 枚举器版本号变化 → 下次 `MoveNext()` 抛 `InvalidOperationException` → 顺着 `MainLoop` 冲出 → 被 `ExceTask` 吞掉 → **该实例线程永久停摆**。

也就是说：**任意一个玩家跨一次格子边界，整张地图就"假死"了**。这是我在这次评审中最想标红的一条。

#### (2) AOI 只认玩家，怪物/NPC/掉落物全被注释掉了

```csharp
// src/Game/LogicServer/World/AOI/NineGridAOIMgr.cs:17-26
class AOIBlock {
    public Dictionary<long, GM_PlayerEntity> players;
    // NPC,
    // public Dictionary<long, GM_NPCEntity> npcs;
    // 敌人
    // public Dictionary<long, GM_MonestEntity> monests;
    // 物品
    // public Dictionary<long, GM_GoodEntity> goods;
}

// src/Game/Datas/GMEntities/GM_Entity.cs:36-37
// public class GM_NPCEntity : BaseEntity {}
// public class GM_MonestEntity : BaseEntity {}
```

MMO 的视野里 90% 的对象是怪/NPC/其他玩家的特效，`AOIMgr` 抽象方法签名也写死了 `GM_PlayerEntity`：

```csharp
// src/Game/LogicServer/World/AOI/AOIMgr.cs:87-88
abstract public void EnterToAOI(GM_PlayerEntity e);
abstract public void LeaveFromAOI(GM_PlayerEntity e);
```

要支持多实体类型，`AOIBlock` 和 `AOIMgr` 的泛型/接口层都要重做。

#### (3) 命中检测根本没实现

```csharp
// src/Game/LogicServer/World/AOI/AOIMgr.cs:94-101
public GM_PlayerEntity[] FindEntitiesInArea(GM_PlayerEntity e, float attackR) { return null; }
public GM_PlayerEntity FindNearestInArea(GM_PlayerEntity e, float attackR) { return null; }
```

而技能结算直接用它：

```csharp
// src/Game/LogicServer/SkillAndBuff/Models/SkillModels/SkillAModel.cs:66-77
GM_PlayerEntity target = SkillWrapper.FindNearestInArea(e, calcResult.attackR);
...
calcResult.defense = target.uProps.defense;   // ← target 恒为 null → NullReferenceException
```

即"放技能"这条链路是**必崩**的（同样会触发线程假死）。战斗系统目前只是个可编译的壳。

#### (4) 两张"主城/野外"地图用的是全局 AOI：一次移动 = 全地图广播

```csharp
// src/Game/LogicServer/World/GameWorld.cs:41-46
if (this.zidOrMapId == 20001) {            // 光明之城（主城）
    this.aoiMgr = new GlobalAOIMgr();      // ← 全局 AOI，没有视野裁剪
}
```

```csharp
// src/Game/LogicServer/World/AOI/GlobalAOIMgr.cs:26-37
public override void BroadMsgToAOI(...) {
    foreach (var playerId in this.players.Keys) this.SendMsg(this.players[playerId], s);
}
```

一张地图 2000 人时（`maxUser=2000` 就配在上限上），一个人动一下 = 2000 次 `PushMessage`。而且 `toPlayers` 参数被忽略，`EnterToAOI` 里对全体玩家做两次全量遍历。

#### (5) 广播没有"一次编码、多次发送"

```csharp
// src/Framework/Core/serializer/MessagePusher.cs:13-29
public static void PushMessage(IdSession s, Message m, long utag, short logicServerId = 0) {
    byte[] msgBody = SerializerHelper.PBEncoder(m);   // ← 每个接收者都重新 protobuf 序列化一次
    byte[] body = new byte[HEAD_SIZE + msgBody.Length];  // ← 每个接收者一次新数组分配
    ...
}
```

AOI 广播给 100 人 = 100 次 protobuf 序列化 + 100 次数组分配。正确做法是"序列化一次，按接收者只改 utag 字段（或保证头尾可复用）"。

同时 `IdSession.Send` 每条消息都 `Unpooled.Buffer()`（`IdSession.cs:39,70`）+ `WriteAndFlushAsync`（每消息一次 flush）。MMO 应该是池化 buffer + 批量写 + 帧末统一 flush。

#### (6) 没有出口背压（背压缺失在 MMO 里会被放大成 DoS）

全程没有检查 `channel.IsWritable` / `ChannelOption.WriteBufferWaterMark`，也没有每连接发送队列上限。一个卡顿的客户端（或恶意客户端不读包）会让该 channel 的写队列无限增长 → 进程 OOM。AOI 广播场景下这是最容易被打死的地方。

#### (7) 视野语义上的小问题

- `LeaveFromAOI` / `ResLeaveAOI.leavePlayers` 里塞的是 `e.uWorldGame.worldId`（每次进世界自增的瞬时 id），而 `SendMsg` 的 utag 用的是 `playerId`——两套 id 混用，客户端侧容易错乱。
- `EnterToAOI` 里 `aoiBlocks[blockX, blockZ]` 没有边界检查，玩家坐标越界（比如被 GM 传送或 dt 抖动）直接 `IndexOutOfRange`。
- 每帧遍历 `horBlockCount × verBlockCount` 全格子（含大量空格子），大地图上纯浪费；应维护"活跃格子列表"。
- 静态 `viewSize=384` 且 `blockSize = viewSize/3 = 128`，不支持视野随场景/画质动态调整。

---

### 4.3 【P1】网关与网络层

#### (1) module 高 8 位塞机器 ID —— 一个会限制整个项目演进的硬编码

```csharp
// src/Framework/Core/net/GatewayMgr.cs:330-334
int macheineId = module;
macheineId = (macheineId & 0x0000ff00) >> 8;   // module 高 8 位 = 目标机器 ID
clientSession.machineId = (short)macheineId;
module = (short)(module & 0x00ff);             // module 只剩低 8 位
```

- **模块号上限 255、机器数上限 255**，MMO 后期加系统很容易撞上限。
- 更别扭的是：**客户端必须知道每个模块该发往哪台机器**，靠 `ClientMachineIdConfig.csv` 人工维护。新增一台机器/迁一个玩法，要同时改客户端和配置，无法服务端自治。
- 正确做法：网关持有一张"逻辑服实例 → 机器"的路由表，客户端只发 module/cmd，由网关查表/查 Session 决定去向。

#### (2) 网关的会话路由表是普通 `Dictionary`，被多个 IO 线程并发读写

```csharp
// src/Framework/Core/net/GatewayMgr.cs:175-177, 300-321
private Dictionary<long, IdSession> distributeKeyMap, accountIdMap, playerIdMap;
...
this.playerIdMap.TryAdd(utag, clientSession);   // 多 Netty IO 线程并发
```

`Dictionary.TryAdd` 不是线程安全的。这是**整个网关的路由枢纽**，一旦错乱就是大面积串号/掉线。必须换 `ConcurrentDictionary`（`GM_EntityMgr` 用了，这里反而没用）。

#### (3) 一条 TCP 承载整台机器的所有玩家 → 队头阻塞

每个目标机器只有**一条**长连接（`machineSet` 按机器建一条），全服流量复用。一个玩家的大包会阻塞同机器所有玩家（TCP 队头阻塞）。MMO 网关-逻辑服之间通常是**多连接 + 按 Session 取模分流**，或直接用可靠 UDP / KCP。

#### (4) 断线处理与消息顺序的边角问题

- `GetClientSession(utag)` 找不到就 `logger.Error` 丢弃。玩家刚登录、`TryAdd` 尚未发生时，服务端抢先下发的消息会直接丢。
- `GetClientUtag` 靠**C# 参数名**决定路由 key（参数名叫 `accountId` 就用 accountId，否则用 playerId，见 `GatewayMgr.cs:304-317`）。改个形参名就悄悄改变路由行为，这类隐式契约在多人协作下迟早出事。
- `OnClientExitFromGateway` 里 `distributeKeyMap.Remove` 等操作没做"是否属于当前会话"的校验，同一玩家重连时可能误删新会话。

#### (5) WebSocket 客户端路径

- 没有 `WebSocketFrameAggregator`：客户端大包分片到达时，**每个分片被当成一条完整消息**处理 → 协议错乱。
- `WebSocketServerHandshakerFactory(..., maxFramePayloadLength: 5MB)`：单帧 5MB 的允许值给了内存打爆的入口。
- 任意 `GET` 都会走握手（不校验 path），`/websocket` 常量形同虚设。
- 握手尚未完成就 `CreateIdSession`，握手失败会留下僵尸 Session。

#### (6) 安全

- 连接建立后**没有任何 token 校验**：`accountId/playerId` 完全由客户端消息语义决定，只要知道对方的 `playerId` 就可能伪造（逻辑服的 utag 来自网关计算，但业务层的越权校验基本靠"参数传进来的是什么就用什么"）。
- 密码 `MD5(upwd)` 无盐（`AuthModule.cs:119,158`）。
- 配置里 **root/123456 明文**（`GameServer.dll.config`）、`IsSsl=false`。
- 没有登录限流、没有防重放、没有单账号互踢（同一账号可多端同时在线，`AddPlayer` 会直接复用已有实体并覆盖 `uPlayer.s`）。

---

### 4.4 【P1】实体与战斗层

1. **只有玩家实体**，怪物/NPC/掉落物是注释掉的（`GM_Entity.cs:36-37`）。MMO 的 AI、刷怪、寻路巡逻、掉落、仇恨列表全无。
2. **`SkillWrapper` 每次技能结算都走反射**（`SkillWrapper.cs:22-29,39-46,58-66`），且 `BroadMsgToAOI` 的 `GetMethod("BroadMsgToAOI")` 没带参数类型（`SkillWrapper.cs:80`），一旦有重载就 `AmbiguousMatchException`。
3. **`SkillTimeLine` 是 struct 且持有 `List<>`**（`SkillTimeLine.cs:43-53`）：按值传递就会丢状态，`Init()` 在副本上调用无效。框架层用可变 struct 做状态机是长期隐患。
4. **Buff/技能时间轴结束判定有一帧延迟**（`SkillTimeLine.cs:101-117`：`endFlag = false` 在节点命中当帧也执行）。
5. **移动是"客户端算、服务端转发意图"**：`ResNavToDst` 只带目标点和速度，服务端不做速度/穿墙校验（`PointToPointNavSystem.cs:34-53`，且 `len==0` 会除零产生 NaN 坐标污染状态）。休闲 MMO 可用，但 PvP/竞技玩法不成立，也无法防加速外挂。
6. **`RoomLogicServer.EnterLogicServer` 的在线计数会泄漏**（`RoomLogicServer.cs:87-107`）：校验失败提前 return 时 `onlinePlayers` 已经 `++`，永不回退；失败 2000 次后该实例永久报 `LogicServerIsBusy`。反复进出还会让计数漂移成负数，容量上限失效。

---

### 4.5 【P0】数据与持久化：会丢档，且必然 OOM

#### (1) 玩家实体永不释放 → 内存泄漏

`GM_EntityMgr.RemovePlayer()` 全项目**没有任何调用点**（只有定义，`GM_EntityMgr.cs:98`）。每个登录过的玩家都会在 `ConcurrentDictionary` 里留一份 `GM_PlayerEntity`，并持有它登录时的 `IdSession`、`Player`、`Account` 对象引用。跑一周必然 OOM，且缓存 LRU 淘汰也救不了（实体持有引用）。

#### (2) 缓存把 `long` 的 hash 当 key → 可能串号

```csharp
// src/Framework/Core/cache/core/LRUCache.cs:43
string hashCode = key.GetHashCode().ToString();
```

`long.GetHashCode()` 是 `(int)(v ^ (v >> 32))`，**不同 playerId 可以同 hash**（例如 `id` 与 `id + 2^32`）。教学场景 id 小不会撞，但这是明确的正确性缺陷。

#### (3) 每次读缓存是 O(n) 线性扫描 + 写锁

```csharp
// src/Framework/Core/cache/core/LRUCache.cs:111
var cacheData = _linkedList.FirstOrDefault(p => p.Key == hashCode);   // O(n) + ReaderWriterLockSlim
```

容量默认 255，MMO 在线几千人时，**每一次玩家数据读取都在锁内做一次链表线性查找**。而且 `Set` 里还 `Task.Run` 去异步改链表（`LRUCache.cs:46-53`），顺序不可控。

#### (4) 没有脏标记 / 没有定期存盘 / 没有落库兜底

- 落库是"每个业务动作里手动调一次 `UpdateDataToDb`"，且 `ExecuteCommandAsync()` **不 await**（`PlayerIDCache.cs:25`）——异常被吞、无重试、无顺序保证。
- `Updateable(entity).Where(id)` 是**全列 UPDATE**，并发写同一行 = 后写覆盖先写（丢更新）。
- 没有定时批量 flush、没有关服存盘、没有 WAL/事务。进程被 kill = 最近所有变更全丢。
- 缓存 LRU 淘汰在线玩家的行时，实体还持有已脱离缓存的对象继续改，之后重新 Load 会出现**两份副本**。

#### (5) Redis 每次调用新建一个连接

```csharp
// src/Game/Core/Db/RedisService.cs:25-42
ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(configurationOptions);  // 每次 TCP 握手
database.SortedSetAdd(name, key, value);
connection.Close(); connection.Dispose();
```

排行榜一次刷新 = 一次 TCP connect + Redis 握手。且所有异常 `catch {}` 静默吞掉。`ConnectionMultiplexer` 设计上就是**进程级单例**，这样用性能差 2~3 个数量级。

#### (6) 每次查询新建 `SqlSugarClient` 且不开连接池

`DBService.GetGameInstance()`（`DBService.cs:23-40`）每次返回新 client 配 `IsAutoCloseConnection=true`。既没有连接池复用，也没有事务边界。

---

### 4.6 【P0】MMO 必需但完全缺失的能力

| MMO 能力 | 现状 |
|---|---|
| 怪物/NPC/AI/刷怪/仇恨 | ❌ 实体类被注释掉 |
| 视野内多类型实体同步 | ❌ AOI 只认 player |
| 战斗（命中/伤害/死亡/复活） | ❌ 命中查询返回 null，技能链路必崩 |
| 聊天（世界/私聊/公会） | ❌ 只有房间内的 `ReqTalkMsg` |
| 好友 / 公会 / 组队 | ❌ 无 |
| 邮件（异步附件） | ⚠️ 只有基于 DB 的拉取，无实时推送 |
| 跨服 / 跨地图交互 | ❌ 网关只做"客户端↔游戏服"转发，**没有服间 RPC** |
| 分线/动态扩容/场景迁移 | ⚠️ 靠人工开多个同图实例（15~18 都是 20002），无自动分线、无法迁移玩家 |
| 任务/活动/副本管理 | ⚠️ 有任务配置与简单进度，无活动框架、无副本生命周期管理 |
| 交易 / 拍卖行 | ⚠️ 只有单机"兑换商品"，无玩家间交易 |
| GM 后台 / 运营工具 | ❌ 无 |
| 监控 / 指标 / 链路追踪 | ❌ 只有 NLog 文本日志 |
| 压测 / 单帧性能预算 | ❌ 无 |
| 热更新（逻辑/配置） | ❌ 配置只在启动加载（`ExcelUtils` 静态字典） |
| 优雅停机 / 存盘 | ⚠️ `Shutdown` 只关 channel 和线程，不存玩家数据 |
| 单账号互踢 / 断线重连 | ⚠️ 有 `reconnectState` 字段，逻辑大半是空的 |

---

### 4.7 【P1】集群与负载均衡的具体 Bug

```csharp
// src/Game/LogicServer/LogicServerFactory.cs:66-89
int maxNum = -1, maxIndex = -1;
for (int i = 0; i < servers.Count; i++) {
    if (servers[i].onlinePlayers > maxNum && servers[i].HasZone(zid)) {   // ← 选的是"人最多"的
        maxIndex = i; maxNum = servers[i].onlinePlayers;
    }
}
```

变量名叫 `maxNum`、比较用 `>`，**实际选出了负载最重的实例**（应该是 `< minNum`）。等于把新玩家持续往最挤的服塞。这类"一行反转"的 bug 在 MMO 里会直接表现为"某个实例先崩"。

另外 `LogicWorkerPool.AddTask` 在实例数为 0 时 `distributeKey % 0` 会 `DivideByZeroException`（网关机器 `LogicServerInst` 全禁用，属于潜在雷）。

---

### 4.8 【P1】工程与运维

| 项 | 现状 | 影响 |
|---|---|---|
| 目标框架 | `net5.0` | 已 EOL，无补丁；SDK 升级要连带改 DotNetty/SqlSugar |
| 配置 | `GameServer.dll.config` 明文 root/123456 | 安全合规问题 |
| 配置热更 | 无 | 改数值要重启整个分区 |
| 日志 | NLog 文本 | 无结构化、无 traceId，排查跨线程问题极难 |
| 配置表 | 手写 CSV 解析（`ExcelUtils` 204 行 switch 只支持 int/long/string/float） | 加字段就崩（`fis[i]` 为 null → NRE）；无校验、无版本 |
| 资源 | `MapDatas/*.json` 每个实例同步加载 | 每个副本房间都重新解析一遍地图 JSON（`WorldIndepRoomMgr.Init` → `new GameWorld()` → `LoadMapData`），没有共享不可变地图数据 |
| 地图配置 | 地图 ID 硬编码在 `GameWorld.LoadAndCreateGameMap`（20001/20002/20003） | 加一张新地图要改代码 |
| 随机数 | `GameUtils.Random` 每次 `new Random()` | 同一 tick 内出生点完全相同；且 `Next(max) % (max-min+1)` 区间算错（`max=20,min=-20` 只能取到 -20~-1） |
| 代码卫生 | 大量未使用 using（`Enyim.Caching.*`、`Microsoft.IdentityModel.*` 等）、`LogicLooper` 引用了但没用到 | 依赖面虚高、编译慢 |

---

## 五、MMO 适用性打分

| 维度 | 评分 | 说明 |
|---|---|---|
| 网关/分区拓扑 | ★★★★☆ | 结构正确，路由实现需要重做（4.3） |
| 网络 I/O | ★★★☆☆ | DotNetty + protobuf 选型对；缺心跳/背压/池化/聚合 |
| 线程与调度 | ★☆☆☆☆ | Actor 名义、跨线程直调、线程=实例、静默假死 |
| 世界/AOI 同步 | ★☆☆☆☆ | 只支持玩家、有必崩 Bug、广播 O(N) 重复编码 |
| 战斗/技能 | ★★☆☆☆ | 时间轴设计思路好，命中/伤害链路不可用 |
| 数据持久化 | ★☆☆☆☆ | 会丢档、会 OOM、Redis/DB 用法反模式 |
| 集群/跨服 | ★☆☆☆☆ | 无服间通信，无分线/迁移 |
| 扩展性 | ★★☆☆☆ | module 8 位、机器 8 位、地图硬编码 |
| 可运维 | ★★☆☆☆ | 只有文本日志，无监控、无热更、无优雅停机 |
| 代码质量 | ★★☆☆☆ | 命名混乱（`logciServerMap`/`macheineId`/`Respones`）、大量 Demo 留白 |

**综合：约 2.3 / 5 —— 方向对、完成度低，不能作为 MMO 生产底座。**

---

## 六、如果一定要基于它做 MMO：改造路线

### 阶段 0：先止血（1~2 人周，必须做，否则连 Demo 都稳定不了）

1. `NineGridAOIMgr.OnNavSystemUpdate` 改成"先收集、后变更"（两段式），修掉必崩的集合修改异常。
2. `MainLoop` 的 `OnUpdate` 加 try-catch + 单帧耗时统计；`ExceTask` 增加"实例线程意外退出 → 告警 + 自动重启实例"。
3. `TaskWorkerPool/LogicWorkerPool` 的队列换 `ConcurrentQueue`，线程改 `new Thread`。
4. `GatewayMgr` 三张路由表换 `ConcurrentDictionary`。
5. `GM_EntityMgr.RemovePlayer` 接到下线流程；`onlinePlayers` 计数改为成功后才增减。
6. `LogicServerFactory` 负载判断 `>` 改 `<`。
7. `GameUtils.Random` 改 `Random.Shared` 并修区间公式。
8. 去掉配置文件里的明文 root 密码。

### 阶段 1：把"世界"变成正确的 Actor（3~5 人周）

9. 定义 `ISceneActor`：所有跨实例调用（进入/离开/迁移/跨图消息）统一走邮件 + 回调，禁止外部线程碰世界状态。
10. 线程模型改为 **固定 N 个 Worker + M 个场景**（N = 核数，M >> N），每帧轮转调度；场景间可迁移。
11. 给 `BaseLogicServer` 加帧预算：单帧 > 16ms 记录 Top-N 耗时热点，超预算时降频广播。
12. 心跳（客户端 ping + `IdleStateHandler`）、退出登录单账号互踢、断线重连状态机补全。

### 阶段 2：重做 AOI 与同步（4~6 人周，MMO 的核心工作量）

13. AOI 抽象成 `AoiObject`（id/type/pos/radius/observer 列表），块内维护 `List<AoiObject>`；玩家/怪/NPC/掉落/子弹统一入 AOI。
14. 视野计算：九宫格 + 距离二次过滤；进/离视野做增量 diff（现有代码思路可复用）。
15. 广播改成"序列化一次 + 按接收者只替换 utag"，配合池化 buffer + 帧末统一 flush。
16. 静态 AOI（建筑/NPC）与动态 AOI 分层，AOI 更新只在"位置变化超过阈值"时执行。
17. 加背压：`channel.IsWritable` 检查 + 每连接发送队列上限 + 超限丢弃低优先级同步包（只保关键帧）。

### 阶段 3：补游戏内容与数据安全（2~4 人月，取决于玩法量）

18. 实体体系扩展：Monster/NPC/Drop/Projectile + 行为树/状态机 + 刷怪器 + 仇恨。
19. 战斗：命中查询（AOI 内圆形/扇形/矩形）、伤害管道、死亡/复活、Buff 叠加规则、技能前摇/后摇。
20. 数据层重写：`PlayerData` 单一 owner、脏标记、定时批量落盘（100~500ms 一批）、乐观锁版本号、事务边界、Redis 连接池单例、关服全量存盘。
21. 社交与跨服：聊天（走网关下行 + 独立的 Chat 服务）、公会、组队、跨图/跨服 RPC（给网关加"服间消息"类型即可，拓扑上不必新增中心节点）。
22. 运维：结构化日志 + Prometheus 指标 + GM 后台 + 配置热更 + 灰度开关。

**合计约 4~7 人月**才能达到"小型 MMO 可上线"的水平（不含美术/客户端/玩法策划），期间基本是把框架层重写 60% 以上。

---

## 七、它适合用来做什么

**适合：**
- 学习/教学"分布式游戏服务器骨架"——网关、分区、逻辑服实例、注解路由、AOI、时间轴技能，这些概念在这套代码里都能看到可运行的样板。
- 房间类游戏（斗地主/麻将/回合制/格斗/帧同步小游戏）：`RoomMgr` + `RoundRoomMgr` + `FrameSyncRoomMgr` 这条路相对完整，这是作者主打的场景。
- 小规模共享世界（几十人同屏的 Demo、H5 挂机、休闲 MMO）：修完阶段 0 的 Bug 后可以跑起来。
- 接单原型/毕设/面试作品：结构清晰、代码量适中、能讲清楚架构。

**不适合：**
- 真 MMO（同屏 ≥ 100 人、多地图、多玩法、长期在线）：AOI/实体/持久化三块都要重写。
- 强服务端权威的竞技/PvP 玩法：移动同步是"客户端算、服务端转发"，无校验。
- 有商业化要求的项目：丢档、串号、内存泄漏、无监控，任何一条都是事故级。

---

## 八、如果目标是"做 MMO"，更划算的路线

1. **换成熟框架**：C# 生态有 ET（国内 MMO 常用，Actor + 协程 + 热更）、Fantasy、JNGame、Orleans（微软，Actor 模型成熟）。它们的 AOI/网络/实体/持久化至少是"完成品"，能省下上面 4~7 人月里的 70%。
2. **保留这套代码的"部署与网关思路"**：`GatewayConfig / LogicServerInst / HttpServerZone` 三张表 + 一机一进程 + 一实例一地图的运维模型确实好用，可以照着在新框架里复刻。
3. **如果必须自研**：按本文阶段 0→3 走，但建议**先把阶段 0 和阶段 1 做完再评估**——做完这两步后代码会面目全非，届时再决定是否继续投入。

---

## 附：关键问题速查表

| # | 严重度 | 位置 | 问题 |
|---|---|---|---|
| 1 | P0 | `src/Framework/Core/task/LogicWorkerPool.cs:95-105` + `BaseLogicServer.cs:131-159` | 帧内异常被吞，逻辑线程永久假死，进程仍显示健康 |
| 2 | P0 | `src/Game/LogicServer/World/AOI/NineGridAOIMgr.cs:438-453` + `:428-432` | 边遍历边删集合，玩家跨格即抛异常 → 触发 #1 |
| 3 | P0 | `src/Game/Entries/Modules/PlayerModule.cs:519,529-552` | 从 Task 线程直调 `EnterLogicServer` 改世界状态（作者自注 TODO） |
| 4 | P0 | `src/Framework/Core/task/TaskWorkerPool.cs:98-107`、`LogicWorkerPool.cs:154-165` | 无锁 `Queue<T>` 被多 IO 线程并发写 |
| 5 | P0 | `src/Game/Core/EntityMgr/GM_EntityMgr.cs:98` | `RemovePlayer` 从未被调用，实体/会话永久泄漏 |
| 6 | P0 | `src/Game/LogicServer/World/AOI/AOIMgr.cs:94-101` + `SkillAModel.cs:66-77` | 命中查询返回 null，放技能必 NRE |
| 7 | P0 | `src/Game/LogicServer/World/AOI/GlobalAOIMgr.cs:26-37` | 主城/RVO 图用全局广播，O(N) 全量推送 |
| 8 | P0 | `src/Framework/Core/serializer/MessagePusher.cs:13-29` | 每个接收者重复 protobuf 编码 + 新数组 |
| 9 | P0 | `src/Game/Core/Caches/PlayerIDCache.cs:25` | 落库 fire-and-forget、全列 UPDATE、无脏标记 |
| 10 | P0 | `src/Game/Core/Db/RedisService.cs:25-42` | 每次调用新建 Redis 连接，异常静默吞 |
| 11 | P1 | `src/Framework/Core/net/GatewayMgr.cs:330-334` | module 高 8 位塞机器 ID，模块/机器各限 255 |
| 12 | P1 | `src/Framework/Core/net/GatewayMgr.cs:175-177,300-321` | 网关路由表 `Dictionary` 并发读写 |
| 13 | P1 | `src/Game/LogicServer/LogicServerFactory.cs:76` | 负载均衡取"最忙"实例（`>` 应为 `<`） |
| 14 | P1 | `src/Game/LogicServer/RoomLogicServer.cs:87-107` | 校验失败 `onlinePlayers` 不回退，容量永久泄漏 |
| 15 | P1 | `src/Framework/Core/cache/core/LRUCache.cs:43,111` | 命中率/正确性双重问题：hash 当 key + O(n) 查找 |
| 16 | P1 | `src/Framework/Core/net/IdSession.cs:39,70` | 每消息 `Unpooled.Buffer` + 每消息 flush，无背压 |
| 17 | P1 | `src/Framework/Core/net/WebSocketServerHandler.cs:84-95` | 缺 `WebSocketFrameAggregator`，5MB 单帧上限 |
| 18 | P1 | `src/Game/LogicServer/World/GameWorld.cs:41-67` | 地图 ID 与 AOI 类型硬编码，加图要改代码 |
| 19 | P1 | `src/Game/Utils/GameUtils.cs:11-16` | 每次 `new Random()`，同 tick 同值 + 区间公式错 |
| 20 | P1 | `GameServer.csproj:5` + `GameServer.dll.config` | net5.0 已 EOL；明文 root/123456；无 token 鉴权 |
| 21 | P2 | `src/Game/LogicServer/SkillAndBuff/SkillWrapper.cs:22-80` | 技能结算全走反射，`GetMethod` 无参数类型易歧义 |
| 22 | P2 | `src/Game/LogicServer/SkillAndBuff/SkillTimeLine.cs:43` | 可变 struct 持有 List，按值传递丢状态 |
| 23 | P2 | `src/Framework/Core/utils/ExcelUtils.cs:105` | 字段名不匹配则 `fis[i]` 为 null → NRE，无配置校验 |

---

*本文档基于源码静态通读得出，未执行编译与运行验证；标注的"必崩/必然"类结论均为代码路径可直接推导的结果。*
