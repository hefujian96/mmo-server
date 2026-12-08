# 消息定序与 Actor 演进

> **状态**：第 3 节的 v1（A 版）在 Mmo/；**C-lite 已在 Mmo-Clite-actor/ 实现**（ActorRuntime + Epoch 围栏 + Seq 校验 + 聊天频道 actor，自测 183/183）。

> 本文记录"同一玩家的消息必须按到达顺序处理"这一不变量的**现行实现**，
> 以及后续两个演进形态（C-lite / C-full）的完整设计，供未来迭代取用。

---

## 1. 问题：顺序在哪里断的

客户端把消息按顺序发到网关，网关的会话邮箱也是按到达顺序排队的。但**"处理函数被依次调用"不等于"下游按顺序执行"**，
因为处理函数可以把工作甩给别处：

| # | 断点 | 位置 | 破坏方式 |
|---|---|---|---|
| 1 | 移动合并 | 网关 `HandleMoveTo` → 50ms 定时器 | 移动最多延迟 50ms 才发，施法立刻发 |
| 2 | 每请求一个 `Task.Run` | 网关 `SceneRpcClient.Fire` | 线程池调度顺序 ≠ 调用顺序 |
| 3 | 每请求一个 `Task.Run` | 所有服务的 `RpcServer.Dispatch` | handler 里 `_scene.Post(...)` 的顺序 ≠ 到达顺序 |
| 4 | 跨服务调用未 await | 各处 | 同上 |
| 5 | 无序号可校验 | 全链路 | 出问题无法证明 |

**真实症状**：玩家"点移动 → 立刻点技能"，施法先被处理，场景用**旧位置**做距离校验：

```csharp
// WorldScene.HandleCastRequest
if (CombatSystem.DistSq(p, target) > skill.Range * skill.Range)
{
    SendCastFail(p, skillId, ErrorCode.OutOfRange);   // 玩家：我明明走到位了
    return;
}
```

---

## 2. 不变式

> **对同一玩家：消息进入网关 session 队列的顺序，就是它在链路上每一个服务里被执行的顺序。**
>
> 跨玩家**不要求**全序（不同玩家可以并发）。这是 actor 模型的标准语义（per-key ordering）。

不追求跨玩家全序：那会退化成单线程，失去并发能力。

---

## 3. 现行实现（v1：A 的实现 + C-lite 的接口形状）

### 3.1 运行时：`Mmo.Shared/Concurrency/OrderedLanes`

```
Post(key, job)  →  该 key 的 FIFO 队列
                →  若该车道空闲，起一个消费任务
                →  消费任务顺序 await 每个 job，队列空即退出
```

语义：
- 同 key **严格 FIFO，永不并发**（前一个 `await` 完成才执行下一个）；
- 不同 key 并行；
- 空闲车道不占线程；
- 一次唤醒连续处理最多 64 条，摊薄唤醒开销。

性能：每消息几十纳秒入队 + 一次跨线程唤醒（按批摊销），相对场景 50ms 帧周期可忽略。

### 3.2 服务端：`RpcServer` 按 playerId 有序派发

```csharp
private void Dispatch(Socket socket, RpcEnvelope req, CancellationToken ct)
{
    long key = RpcCodec.PidOf(req.OpId);          // "pid:123|acc:...|trace:..."
    if (_lanes.Post(key, () => ExecuteAsync(...))) return;
    _ = Task.Run(() => ExecuteAsync(...), ct);     // 车道被拒时降级
}
```

- 有 `OpId` 的请求 → 按 playerId 分车道；
- 没有 `OpId` 的请求（场景下行推送批次）→ 共享车道（key=0），保证批次之间也有序，
  避免客户端"先收到新状态、再收到旧状态"。

**场景侧因此不需要额外改造**：handler 只是 `_scene.Post(...)`，入口有序后，
世界状态推进顺序就与玩家指令顺序一致（场景仍是单 looper = World Actor）。

### 3.3 网关：会话消费者是唯一写者

1. **移动合并搬进会话邮箱**：50ms 定时器不再直接发 RPC，而是往会话邮箱投一条内部消息
   （`InternalFlushMove`），由**同一个消费者**执行；
2. **命令改为 await**：`Cast` / `Attack` / `Pickup` 在会话消费者里
   `await FlushPendingMoveAsync()` 之后再 `await _scene.XxxAsync(...)`，不再 `Task.Run`；
3. 效果：同一玩家的"刷移动"和"命令"由**单写者按队列顺序发送**，
   到达场景的顺序 = 会话队列顺序。

`ISceneService` 新增有序版本（默认实现退化为同步投递，进程内直调不受影响）：

```csharp
Task MoveToAsync(long pid, float x, float z);
Task CastAsync(long pid, int skillId, long targetWorldId);
Task AttackAsync(long pid, long targetWorldId);
Task PickupAsync(long pid, long dropWorldId);
```

### 3.4 观测

| 指标 | 位置 | 期望 |
|---|---|---|
| `castRangeFail` | 场景 `[frame]` | 施法因超距被拒的次数（乱序温度计），应接近 0 |
| `LaneStats` | `RpcServer.LaneStats` | 车道数/投递/执行/失败/拒绝/最大队列/单项最大耗时 |
| 有序车道单测 | `SelfTest` | 同 key 顺序、串行度=1、跨 key 并行、异常隔离 |

### 3.5 已知边界（v1 未覆盖）

1. **网关 → 场景的等待会阻塞该玩家后续消息**（正确语义，但 `enter` 这类 2 次 RTT 的请求会短暂队头阻塞）；
2. **下行推送**走共享车道，全局串行（~800 批/秒无压力，但继续涨需要按 shard 分车道）；
3. **无 `Seq` 校验**：顺序靠"单写者 + 单消费者"结构性保证，没有端到端断言；
4. **跨服务调用**仍由各 handler 自行决定是否 await（目前 `HandleGlobalAsync` 是 await 的）。

---

## 4. C-lite：完整的 Actor 运行时（已实现，见 `Mmo-Clite-actor/`）

C-lite = 把 v1 的 `OrderedLanes` 升级为显式 Actor 抽象，**状态归属不变**。

### 4.1 Actor 定义

```csharp
sealed class PlayerActor
{
    public long PlayerId;
    public long Epoch;          // 围栏令牌：每次绑定会话 +1
    public Mailbox Box;         // 有界 FIFO + 合并规则
    public long NextSeq;        // 出站序号（校验用）
    public long LastExecSeq;    // 入站已执行的序号
    public ActorState State;    // Active / Idle / Draining / Closed
    public long LastActiveMs;
}
```

### 4.2 统一信封

```csharp
struct PlayerCommand
{
    public long PlayerId;
    public long Epoch;          // 旧会话的命令直接丢弃
    public long Seq;            // 单调递增，仅用于断言/去重
    public ushort Kind;         // Move/Cast/Attack/Pickup/Chat/Trade/Control
    public bool Mergeable;      // 只有 Move 为 true
    public long EnqueuedAtMs;
    public string TraceId;
    public byte[] Payload;
}
```

### 4.3 信箱语义

| 规则 | 说明 |
|---|---|
| 单 FIFO | 不用优先级队列（优先级会破坏 move→cast 顺序） |
| 合并 | 队尾是 `Mergeable` 且新消息也是 → **替换** |
| 遇不可合并先 flush | 新命令到达时，队尾未执行的 move 标记为已定序 |
| 控制旁路 | `Leave/Disconnect` 作为取消信号，在当前命令后立即生效 |
| 有界 | 1024 条 / 256KB；满了丢 `Mergeable`，命令满则 TCP 背压 |
| TTL | 状态类消息 200ms 过期 |

### 4.4 执行器

- **每车道一个任务（忙时存在）**：实现简单、跨 actor 完全隔离（当前 v1 即为此形态）；
- **固定分片 + 轮转**：线程常驻、开销更低，但慢 handler 会连累同分片的其他 actor
  （适用：消息密度 >10 万/秒且 handler 全非阻塞）；
- 不采用"每消息一个 Task.Run"（1~2µs/条调度开销 + 顺序不可控）。

### 4.5 生命周期与围栏

| 事件 | 动作 |
|---|---|
| SelectPlayer | `Epoch++`，清空信箱，`NextSeq=1` |
| EnterScene | 命令进场景 → `_scene.Post(Enter)` |
| 断线 | `Control.Leave` 旁路 → 执行完当前命令后 `LeaveScene`；`Epoch++` 使在途旧命令失效 |
| 重连 | 新会话 `Epoch++`；旧 Epoch 命令丢弃并计 `staleDropped` |
| 空闲 5 分钟 | 转 `Idle`，释放状态缓存 |
| 服务重启 | Actor 重建，`Epoch` 从 Base 读回 |

### 4.6 跨实体操作

**铁律：两个 Actor 之间不允许互相 await**（死锁）。

| 场景 | 做法 |
|---|---|
| 交易 | `TradeActor(tradeId)`，两个玩家各自投递 |
| 组队 | `TeamActor(teamId)` |
| 私聊 | 单向投递，不等待 |
| 聊天频道 | `ChannelActor(channelId)` 定序后扇出 |
| PVP | 由场景 World Actor 统一裁决 |

### 4.7 落地步骤

| 阶段 | 内容 | 工作量 |
|---|---|---|
| 1 | Actor 运行时（信箱/生命周期/围栏/指标）替换 `OrderedLanes` | 2 天 |
| 2 | `RpcEnvelope` 加 `PlayerId/Epoch/Seq`；各服务接入 | 1 天 |
| 3 | 网关 actor 化（移动合并进信箱、Epoch 围栏） | 1.5 天 |
| 4 | 交易/聊天按 Actor 语义调整（`TradeActor`/`ChannelActor`） | 0.5~2 天 |

---

## 5. C-full：状态宿主 Actor（远期）

C-full = 玩家状态由 Actor **独占**，其他服务通过消息访问。

### 5.1 放置

```
PlayerId --hash--> ActorHost（进程）
每个 ActorHost 托管 N 个玩家 Actor
放置表存 Redis：playerId → host:port（带版本号）
```

### 5.2 关键约束：场景不能 Actor 化

场景是**共享世界模拟**（A 打 B、B 的 AOI 包含 A、格子归属），必须在同一线程按固定顺序推进。
C-full 在场景侧的正确形态仍是：

```
场景 = 1 个 World Actor（单 looper）
     + 每个玩家 1 条有序入口队列（只定序，不持状态）
```

**玩家状态（位置/HP/光环）仍在 looper 线程上读写**，Actor 只负责"指令有序进入"。

### 5.3 跨 Actor 协作

C-full 的难点不在技术，而在**业务模型**：

- 交易：`TradeActor` 持交易会话状态，两个玩家 Actor 只发命令、不互等；
- 组队：`TeamActor` 同理；
- 副本/跨服：`InstanceActor`；
- 所有"两个玩家互等"的写法都要改成"通过第三方 Actor 串行裁决"。

### 5.4 C-full 的收益与代价

| 收益 | 代价 |
|---|---|
| 玩家状态本地化（缓存命中率高） | 交易/组队逻辑重写（死锁模型） |
| 水平扩展（加 ActorHost 即可） | 放置/迁移/故障恢复复杂 |
| 天然一致（单线程持有） | 场景仍需 World Actor，模型不统一 |
| — | 13 天起步，调试成本显著上升 |

### 5.5 何时才值得

- 单地图/单线容量已经打满，必须做**地图分片**；
- 玩家状态被多个服务频繁读写，出现一致性事故；
- 有明确的跨服/跨线需求。

当前规模（单图 1800 人）**不需要** C-full。

---

## 6. 三形态对比

| 维度 | v1（A 实现 + C-lite 形状） | C-lite | C-full |
|---|---|---|---|
| 消除乱序 | ✅ | ✅ | ✅ |
| 统一抽象/生命周期 | 部分（仅车道） | ✅ | ✅ |
| 状态本地化 | ❌ | ❌ | ✅ |
| 交易/组队改造 | 不需要 | 不需要 | 必须重写 |
| 场景适配 | 直接 | 直接 | 仍是 World Actor |
| 工作量 | 已完成 | +5~6 天 | +13 天 |
| 风险 | 低 | 中 | 高 |

**升级触发条件**：
- 出现第 2~3 个"需要 per-entity 定序"的域（队伍/交易/频道）→ 升 C-lite；
- 需要地图分片或状态本地化 → 才考虑 C-full。

---

## 7. 验收清单

| # | 项 | 期望 |
|---|---|---|
| 1 | 有序车道单测 | 同 key 顺序、串行度=1、跨 key 并行、异常隔离 |
| 2 | `castRangeFail` | 压测中接近 0 |
| 3 | `LaneStats.err` | 0 |
| 4 | 压测 fps / enterP99 | 不回退（允许 +5%） |
| 5 | 聊天频道顺序（C-lite 阶段） | 客户端收到顺序 = 服务端受理顺序 |
| 6 | 交易顺序（C-lite 阶段） | 不出现"先撤后下" |

---

## 8. 相关代码

| 文件 | 作用 |
|---|---|
| `Mmo/src/Mmo.Shared/Concurrency/OrderedLanes.cs` | 有序车道运行时 |
| `Mmo/src/Mmo.Shared/Rpc/RpcProtocol.cs` | `RpcServer` 按 playerId 有序派发 |
| `Mmo/src/Mmo.Server.Gateway/GatewayService.cs` | 会话单写者、移动合并进邮箱 |
| `Mmo/src/Mmo.Server.Gateway/Rpc/SceneRpcClient.cs` | 有序版 RPC 调用 |
| `Mmo/src/Mmo.Shared/Contracts/IServerContracts.cs` | `MoveToAsync` 等有序接口 |
| `Mmo/tests/Mmo.SelfTest/Program.cs` | `TestOrderedLanes` |

---

## 9. 待办：消息分级（分车道）——**已决策暂不实施（2026-12-08）**

### 9.1 决策

当前所有客户端上行消息**仍严格单队列串行**（现有会话邮箱，候选方案中的"A 道"）。
分车道方案**只记录、不实施**；等做到聊天/背包/拍卖/公会等对应功能时，再按当时的实际延迟数据决定。

原因：
- 现有规模下每个玩家的跨服务 RPC RTT 很小（同机 0.1~1ms），队头阻塞的绝对代价低；
- 分车道会引入"跨车道依赖"这个新风险类别（选角未完成就收到背包请求、装备属性未同步就攻击），
  在没有真实延迟痛点前不值得付出这个复杂度；
- 保序是我们刚修复过的回归高发区，改动要等到有数据支撑时再做。

### 9.2 分级方案（备忘，实施时直接照做）

**A 道（世界/状态，严格串行）**：`ReqAuth`、`ReqPlayerList`、`ReqSelectPlayer`、`ReqEnterScene`、
`ReqMoveTo`（仍 50ms 合并）、`ReqAttack`、`ReqCast`、`ReqPickup`。

**B 道（独立业务，自身串行、与 A 并行）**：
- 聊天：`ReqChatSend`、`ReqChatHistory`
- 社交：`ReqFriendAdd/Remove/List`、`ReqGuildCreate/Join/Leave/Info`
- 邮件：`ReqMailList/Send/Claim`
- 拍卖：`ReqAuctionList/Sell/Buy/Cancel`
- 物品：`ReqPullBackpack`、`ReqEquip`、`ReqUnequip`、`ReqDestroyItem`
- 排行/调试：`ReqRankTop`、`ReqDebugGrantItem`

**C 道（无状态，不进队列）**：`ReqHeartbeat`（直接回包）。

**非客户端消息**：`GatewayPush`（场景下行批次）走 RPC 服务端共享车道；`InternalFlushMove` 在 A 道邮箱内。

### 9.3 实施时必须满足的三条硬约束

1. **B 道等"角色已选定"**：入口等待 `InBaseTcs`（聊天等 `InSceneTcs`），否则并发会把"选角未完成"的请求拒掉；
2. **影响战斗结算的写操作不能放 B**：目前装备只改 Base 数据、场景不感知，可放 B；
   **一旦场景开始消费装备属性，`ReqEquip/ReqUnequip` 必须移到 A 道**（或加显式屏障）；
3. **断线清理先停 B 道**：`Kick` 里先拒绝新任务、等在途完成（带超时），再 `LeaveScene`/`MarkOffline`。

### 9.4 重新评估的触发条件

满足任意一条再启动：

| 触发条件 | 说明 |
|---|---|
| 移动/施法的 P99 延迟出现"被非场景 RPC 拖住"的证据 | 埋点：按 msgId 统计会话内排队时长 |
| 跨机部署后网关↔Base/Chat/Trade 的 RTT > 5ms | 队头阻塞开始可感知 |
| 聊天/拍卖/背包成为高频操作（> 每人 2 次/分钟） | 绝对阻塞时间变大 |
| 场景开始消费装备/背包属性 | 触发 9.3 第 2 条，必须先做分级 |

### 9.5 实施验收

- "移动→施法" 10 万次 `castRangeFail=0`（不能因分车道回归）；
- 注入 200ms 的 Chat RPC 延迟时，移动/施法的 P99 不受影响；
- `[metrics]` 无新丢包；B 道队列深度可见、有界。

### 9.6 代码落点（实施时）

```csharp
// 单点判定，避免散落在 switch 里
private static bool IsParallelLane(uint msgId) => ...;

// DispatchAsync 最前面分流
if (IsParallelLane(msgId)) { session.ServiceLane.Post(() => HandleGlobalAsync(...)); return; }
```

`ServiceLane` = 有界队列 + 单消费者（B 道内部仍串行）。

---

## 10. 全局服务的单线程 actor 化（**已实施 2026-12-08**）

### 10.1 为什么是这三个服务

| 服务 | 状态 | 原模型 | 新模型 |
|---|---|---|---|
| **Chat**（频道） | 全服共享的内存 list | 全局 `_lock` | **单线程 actor**（无锁） |
| **Center**（公会/好友/排行） | 全服共享的内存字典 | 全局 `_lock` + 锁内 DB 写 | **单线程 actor**（无锁）+ handler 线程落库 |
| **Trade**（拍卖/邮件） | 全服共享的内存表 | 全局 `_lock` + 锁内 DB 写 + 锁内调 Base | **单线程 actor** + 落库在 actor 外 + 调 Base 在 actor 外 |

判据：**状态全服共享、操作纯内存、QPS 低**。网关/Base/Data/Login 是 I/O 密集型，保持异步模型不变。

### 10.2 实现

- 基元：`Mmo/src/Mmo.Server.Global/SingleThreadActor.cs`
  - 专用线程 + `BlockingCollection<Action>`；
  - `RunAsync(fn)` 投递并返回 `Task<T>`（handler await 它，不阻塞线程池）；
  - `Post(fn)` 单向投递（旁观/非关键）。
- handler 改成异步：`GlobalRpc.HandleAsync<T>`（`Mmo/GlobalShared.cs`）。

### 10.3 两条硬规则

1. **actor 里禁止 I/O**（DB/Redis/调 Base）。一次 200ms 的 DB 抖动会把整个 actor 停 200ms，比加锁更糟。
2. **涉及资产的写必须"回包前落库"**：
   - 模式：actor 内只改内存并收集 `List<Action>`；回到 handler 线程同步执行这些落库动作，再回包。
   - 不能用异步写回：拍卖/邮件崩在"已回包、未落库"的窗口里会丢记录甚至丢物品。

### 10.4 结果

| 项 | 结果 |
|---|---|
| `SelfTest` | 172/172 |
| `GlobalTest`（公会/排行/邮件/拍卖 端到端） | **37/37** |
| 锁 | Chat/Center/Trade 的 `_lock` 全部删除 |
| 顺序 | 拍卖"先到先得"、聊天频道顺序由 actor 线程天然保证 |

### 10.5 遗留

- `GlobalDb` 仍是同步 DB 调用（在 handler 线程上执行）；要彻底异步化需要把 RPC handler 与落库解耦成"两阶段 + 幂等重放"；
- `UpdateRank` 的 Redis 写仍在 handler 线程（可丢的展示数据，暂不处理）。
