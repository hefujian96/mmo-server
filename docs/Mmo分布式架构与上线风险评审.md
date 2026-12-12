# Mmo 分布式架构与上线风险评审

> 2026-12-12 · 主工程 [Mmo.sln](../Mmo/Mmo.sln)，提交 `ea960ab`。本轮按会长期运营、支持手机切网和重连、交易与资产需要对账的 MMO 手游评估。未指定在线目标、机型、运营区数量和恢复时限，文中的验收目标是工程建议。没有把独立实验工程的能力计入主工程。

## 1　结论与改造顺序

**建议保留网关会话、地图线单写者、角色资产服务和全局业务状态线程。当前架构适合继续开发和受控联调，尚不建议直接承接不可回档的正式经济系统，也不宜直接给所有有状态服务增加可写副本。**

项目做得最好的是把高频模拟、网络和低频业务放进不同的执行环境。主要缺口出现在这些环境交接时。会话能排队，无法单独裁决另一个网关上的旧会话。数据库能提交一个批次，无法由此推断整个玩家操作已经完成。统计时应分别看实时体验、资产正确性和故障恢复。

| 优先级 | 决策 | 依据与影响 | 最小验收 |
|---|---|---|---|
| P0 · 开放正式交易前 | 修正固定价成交和资产确认，建立可重试的业务单据 | 固定价成交路径未见买家扣款，邮件存取未包含附件，部分物品写失败仍可能回成功 | 一笔交易完整对账，超时、重试、重启后仍只有一次净变更 |
| P0 · 持久化 | 分开处理快照、流水和待发送操作，按编码字节切批 | 已复现旧进度后写、同键流水覆盖、样例批次超过 RPC 上限 | 低版本不能覆盖高版本，流水无丢失或重复，可写批次不会被异常记录拖住 |
| P0 · 默认多地图部署 | 给每个 WorldScene 独立的状态聚合与编码缓冲 | 当前共用的 Flush 会处理另一张图的数据。并发集合只保护了部分访问 | 两张地图交错运行，互不消费对方的脏数据。各自帧号与编码内容可验证 |
| P0 · 跨网关、多线重连前 | 建立带版本的角色归属，拒绝过期命令 | 本地顶号已有条件删除，跨进程仍缺少可核验的归属版本。同图重进可再次分线 | 旧网关迟到的离场、存位置和推送均不能影响新会话 |
| P1 · 扩容前 | 修复实例发现、定序降级、回包完整性和超时预算 | 注册过期以服务整键为单位。车道数耗尽会绕开定序。部分发送未处理短写 | 实例退出后不再被选中，过载时顺序不变，慢连接不破坏帧边界 |
| P2 · 实测后决定 | 合并低流量玩法宿主、增加连接并行度、按热点拆分状态 | 现有容量记录主要来自单机历史场景压测 | 用真实热点与故障场景证明收益，再增加部署复杂度 |

**证据口径。** “隔离验证”使用主工程实际编译出的类、内存写入器和本地编码器。没有连接线上服务。“源码确认”说明代码存在该路径。“风险”是给定时序或负载下的推断。评审没有把推断描述为已发生的线上事故。第 10 节附复现步骤和限制。

## 2　分布式拓扑与状态归属

[开发脚本](../Mmo/scripts/dev-stack.ps1#L36) 默认启动 15 个宿主，Scene A 在同一进程托管 `1:0` 和 `2:0` 两条地图线。可选第二台网关和 Scene B。进程隔离有利于分别排查 CPU、网络和数据库问题，故障恢复还需要明确谁能接管状态。

```mermaid
flowchart LR
    C[手游客户端] -->|HTTP| L[Login]
    L -->|选网关| R[(Redis)]
    C <-->|TCP| G[Gateway]
    G -->|首次分线| N[Line]
    S[Scene] -->|注册和续约| N
    G -->|进图和操作| S
    S -->|批量反向推送| G
    G --> B[Base]
    G --> U[Center / Chat / Trade]
    G --> P[六个玩法服务]
    S -->|经验、拾取、离场| B
    U -->|资料与资产| B
    P -->|属性与资产| B
    B -->|攒批或紧急写| D[Data]
    D --> M[(MySQL)]
    B -->|角色加载| M
    B -->|排行| R
    U -->|关系与交易等| M
    P -->|各自业务表| M
```

图中只画主要依赖。注册、通知和部分服务间同步省略。**Data 负责 Base 转交的变更。** Login、Center、Trade 和多个玩法服务还有自己的数据库访问路径。是否能横向扩容，取决于第二个实例能否独立作出正确决策。

| 服务 | 当前做得好的部分 | 扩容边界与建议 |
|---|---|---|
| Login、Gateway | 登录短请求与玩家长连接独立。Gateway 记住具体场景端点，后续移动无需逐条查询 Line | Login 可按请求分流。Gateway 可按连接扩展，但要解决跨网关会话接管，区分公网接入地址和内网回推地址 |
| Line、Scene | Line 只负责选择地图线，Scene 自己推进空间和战斗。新增地图线能利用更多核心 | Line 保存最近上报，未做容量预留。多实例需要一致的线路目录。Scene 按地图线扩容，单张热点地图仍受一条 looper 的帧预算约束 |
| Base、Data | 多个玩法通过 Base 修改角色资产，存储实现可替换。Data 的一个写入批次使用一个数据库事务 | Base 对同一角色需保持唯一写入者。按玩家分片并带归属版本。Data 只有在写入具备版本、幂等和有序分区后才适合扩大并行度 |
| Center、Chat、Trade | 不同玩家对同一业务对象的竞争由状态线程裁决。Chat 把接收者分发交给网关 | 多开进程会生成多份状态。优先按区隔离。公会按公会 ID、频道按频道范围、交易按拍品或市场划分，跨分片操作需要显式协调 |
| Activity、Shop、Life、Battle、Dungeon、Home | 各自持有规则和业务表，能独立测试和发布 | 本地玩家车道不约束另一台实例。只有数据库条件更新、唯一约束或统一写入者能覆盖的业务才可直接多开。低流量服务可以保留模块边界、共用宿主，但要保留独立并发配额 |

不建议优先重写为统一 Actor 框架、增加消息中间件或把所有缓存迁到 Redis。上述正确性问题需要先明确状态归属、成功条件和恢复记录，更换框架本身无法补齐这些语义。

## 3　线程模型评审

### 3.1 哪些串行化值得保留

| 执行模型 | 实际调度和收益 | 主要瓶颈 | 建议 |
|---|---|---|---|
| [Login](../Mmo/src/Mmo.Server.Core/Http/LoginHttpServer.cs#L71) | 每连接异步任务，账户查询时可释放工作线程 | 开服时登录请求、数据库连接与网关选择同时增加 | 对登录并发和查库时间设预算，返回明确的排队或繁忙结果。单独压测登录洪峰 |
| [Gateway](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L197) | 每连接异步收发，邮箱单消费者逐项 await。同一连接的选角、进图、施法保持顺序 | [上行邮箱](../Mmo/src/Mmo.Server.Gateway/Session/Sessions.cs#L52) 无固定容量。购买等慢 RPC 占住逻辑消费权，后续移动、心跳响应也要排队 | 给邮箱设置条数、字节和最老等待时间预算。仅合并可覆盖的输入。若将慢业务异步发出，完成后回投邮箱并校验会话版本 |
| [Line](../Mmo/src/Mmo.Server.Global/LineService.cs#L105) | 注册与分配主要走共享车道，读最近负载快照，避免场景热路径依赖调度中心 | 每次分配遍历线路。上报间隔内并发进图可集中到同一条线 | 按地图维护候选集和短期预占。入场确认或超时释放，Scene 最终检查容量 |
| [Scene](../Mmo/src/Mmo.Core/Actor/SceneScheduler.cs#L148) | 专用 looper 依次 Pump、Tick。单个世界的实体、战斗、AOI 共享一套时间和写入顺序 | 一条 looper 可挂多图，每图耗时相加。静态按场景数量分配无法反映不同地图的实时负载 | 按帧耗时分位数、观察者数量和消息年龄放置新地图。热点线单独占一个 looper，迁移前先实现归属交接 |
| [Base](../Mmo/src/Mmo.Server.Core/Base/AssetService.cs#L99) | 角色车道、异步加载门和角色锁分别控制请求顺序、重复加载和内存临界区 | AddItem 等在角色锁内同步等待远程写库。高水位下还可能持有待写字典的锁直写，扩大阻塞范围 | 保持同角色有序，锁内生成不可变变更，在锁外异步提交。未确认前用待提交状态阻止冲突写入和提前成功 |
| [Data](../Mmo/src/Mmo.Server.DataHost/Program.cs#L88) | 批次事务减少提交次数。按车道 0 串行处理便于理解 | 多个角色的普通写和紧急写在同一车道等待同步 SQL。批内逐条执行，长批次会拖慢后续紧急请求 | 先限制批次字节、语句数与事务时长。再按稳定玩家分区并行，保留同一玩家的提交先后 |
| [Center、Chat、Trade](../Mmo/src/Mmo.Server.Global/SingleThreadActor.cs#L29) | 各自一条专用状态线程。跨玩家操作回到同一状态上检查，外部 I/O 多在 actor 之外 | 一个慢委托可拖慢整个进程的共享业务。actor 外的数据库写入可能与内存修改次序不同 | 限制单次委托工作量，记录队列年龄。外部落库用对象版本或按对象串行写，跨 await 返回后再次校验 |
| [六个玩法服务](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L91) | 线程池上的玩家车道适合低频请求，无需每个玩家或玩法配置专用线程 | 同步 SQL 占用线程池。单个请求内串行查询多个角色会放大尾延迟 | 数据库 I/O 异步化并限制并发，批量查属性。让限购和次数变更具备数据库原子性 |

**一个判断卡顿的例子。** 玩家先购买再施法，网关可以继续收包，场景也可维持 20 Hz。只要该会话的消费者仍在等 Shop，施法还没有进入场景。此时增加场景线程不会改善技能响应。先记录 OnFrame 到 DispatchAsync 的时间，再分别看下游 RPC 和场景邮箱等待。若拆开处理，必须保留登录、换图、断线等生命周期操作的先后约束，不能直接为每条指令启动并行任务。

### 3.2 多地图共用下行仍有风险

本版已经把状态和战斗的外层字典改为并发字典，并把部分临时数组放到线程本地。仍有三个共享边界。

1. [SceneHost](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L88) 在创建所有 WorldScene 之前只创建一个 SceneDownlink。每张图都会在自己的 [Tick](../Mmo/src/Mmo.Server.Scene/WorldScene.cs#L432) 里调用 FlushStates 和 FlushCombat。
2. [FlushStates](../Mmo/src/Mmo.Server.Scene/SceneDownlink.cs#L799) 与 [FlushCombat](../Mmo/src/Mmo.Server.Scene/SceneDownlink.cs#L888) 遍历全部玩家，读写的是可变的 Dirty、编码数组和事件 List。隔离验证中，模拟两张图分别放入一份状态和一个事件，第一次 Flush 就取走了两份状态和两份事件。第二次没有新增包。该结果证明刷新范围跨玩家，未模拟线上并发损坏。
3. [EncodeBody](../Mmo/src/Mmo.Server.Scene/SceneDownlink.cs#L1112) 还会向同一实例的 _scratch 编码后再复制。两个 looper 可能在编码与复制之间交错。只给外层字典加并发保护不足以保证这一段安全。

**建议分离聚合和传输。** 每个 WorldScene 独占暂存区、帧号、编码临时内存。只将已完成编码、所有权清晰的消息交给进程级发送器，继续复用按网关分组、切批、缓冲池和发送线程。仅改为线程本地仍可能混合同一 looper 上不同地图的帧号。临时把 looper 数改为 1 可用于对照实验，无法解决全量刷新范围和多图争用帧预算的问题。

## 4　RPC、消息顺序和背压

### 4.1 设计上有效的部分

- [RpcClient](../Mmo/src/Mmo.Shared/Rpc/RpcClient.cs#L104) 复用连接，用 RequestId 匹配并发响应。按端点调用可以把场景推送送回指定网关。移动等高频输入采用单向发送，省去大量无内容的响应。CallAsync 有在途上限和超时处理。
- [RpcServer](../Mmo/src/Mmo.Shared/Rpc/RpcProtocol.cs#L509) 收包后投递车道，避免让一个慢 handler 阻止同一连接的所有请求被读取。不同玩家可以并行，同键请求等待前一项完成。按方法加 OpId 的结果缓存能减少短时间重复处理。
- 场景的 [PushBatchBudget](../Mmo/src/Mmo.Shared/Messages/PushBatchBudget.cs) 把单帧容量作为切批依据。建议把这种字节预算移植到写库批次和大列表响应。

### 4.2 需要收紧的契约

| 现状与证据 | 实际后果 | 改法 |
|---|---|---|
| [OrderedLanes](../Mmo/src/Mmo.Shared/Concurrency/OrderedLanes.cs#L65) 默认上限 100,000 个非零键，空车道保留。新键被拒后 [Dispatch](../Mmo/src/Mmo.Shared/Rpc/RpcProtocol.cs#L514) 转为 Task.Run | 上限与进程生命周期内见过的键数相关。长时间运行后新玩家可能失去同键顺序，即使当前在线不多 | 可选固定数量的哈希分区，权衡同分区慢请求的影响。或安全回收空车道，保证不会并存两个消费者。饱和时显式拒绝或排队，禁止绕开顺序 |
| 车道键来自 OpId，空值进入车道 0。Scene 的四个发送分片面向同一网关时会复用同一端点客户端，GatewayPush 还会汇入该网关的共享车道 | 发送线程数不能直接推导出并行网络吞吐。DataWriteBatch、LineAssign 也各自有共享排队点 | 把调度键、业务幂等键和链路追踪号拆分，按接收端实际瓶颈决定是否分片。先测连接发送锁、车道等待和接收端分发时间 |
| [RpcClient.CallOnceAsync](../Mmo/src/Mmo.Shared/Rpc/RpcClient.cs#L204) 建连、发送、等响应各有时间开销。Gateway 通用调用等响应约 3 秒，[Data 写](../Mmo/src/Mmo.Server.Data/RemoteDataWriter.cs#L35) 约 10 秒，幂等请求的 504 可重试一次 | 上游已超时，下游可能继续提交。原 timeoutMs 不能被当作端到端上限 | 整条链传递剩余预算，记录排队和发送所耗时间。写操作超时返回“结果待确认”和可查单号，避免将超时直接当作未执行 |
| [幂等结果缓存](../Mmo/src/Mmo.Shared/Rpc/RpcProtocol.cs#L558) 只覆盖已声明幂等、非单向、有 OpId 的近期调用，进程内约一万条。网关重新发起业务会生成新 trace | RPC 层重传与玩家重新点击属于两个不同问题。重启后内存去重失效 | 给购买、发奖、退款、托管分配稳定业务 ID。用数据库唯一键记录阶段、结果和金额。相同操作重复提交返回原结果 |
| [RpcClient 发送](../Mmo/src/Mmo.Shared/Rpc/RpcClient.cs#L414) 已循环写完，然而 [RPC 响应](../Mmo/src/Mmo.Shared/Rpc/RpcProtocol.cs#L625) 与 [网关批量写](../Mmo/src/Mmo.Server.Gateway/Net/TcpServer.cs#L224) 没有用实际发送字节数推进游标 | 若出现部分发送，未写完的数据可能被丢弃，网关还会归还池化内存并按整批记统计 | 单段及多段发送均循环至全部发送，正确推进段内偏移。模拟每次只写一部分，验证收端逐帧解码与缓冲回收 |
| [EnsureConnectedAsync](../Mmo/src/Mmo.Shared/Rpc/RpcClient.cs#L319) 缺少并发建连合并，接收循环结束会修改共享运行状态并清理 pending | 多个调用在冷启动或重连时可能同时建连，旧连接结束可能影响新一代请求 | 单端点同一时刻只执行一次建连。为 socket 和 pending 增加连接代次，旧循环只清理自己这一代 |

### 4.3 哪些消息可以丢

背压要看被丢弃的业务含义。不同链路应有不同的过载结果。

| 消息 | 当前策略及风险 | 建议行为 |
|---|---|---|
| 移动、远处朝向、受击数字 | 网关合并移动，场景有观察距离降频、拥塞反馈和批量编码。这些是适合手游的优化 | 保留最新值，按距离和连接质量降低频率，统计两次有效更新之间的时间 |
| 进入视野、离开视野、死亡 | [可丢弃列表](../Mmo/src/Mmo.Shared/Protocol/MsgId.cs#L292) 含 ResEntityEnter、ResEntityLeave，增量可能没有对应的后续纠正。不同优先级队列也不提供跨队列统一顺序 | 为视野基线和增量加代次或序号，检测缺口后请求小范围快照。实体生命周期事件优先于可以重建的表现包 |
| 技能、拾取、入场 | [场景邮箱](../Mmo/src/Mmo.Core/Actor/SceneActor.cs#L43) 最多 32,768 条，每轮最多 4096 条。[SceneService](../Mmo/src/Mmo.Server.Scene/SceneService.cs#L42) 多处投递没有使用返回值 | 入场失败即时回繁忙。技能和拾取应返回明确结果或可查询状态。满载时优先合并移动，给离场和必要控制消息留容量 |
| 奖励、扣费、结算 | [BaseEgress](../Mmo/src/Mmo.Server.SceneHost/BaseEgress.cs#L42) 队列有界，四个异步消费者。入队失败会计数，任务正常返回就计 done。非零 RPC 或业务错误未必抛异常 | 在确认成功前保留待处理记录，处理者检查外层和业务结果。按角色或业务单号定序，记录未完成时长，恢复后补发并去重 |

## 5　角色缓存、存储和一致性

### 5.1 角色数据存在多个更新源

[BaseService](../Mmo/src/Mmo.Server.Core/Base/BaseService.cs#L41) 的 30 秒档案缓存能省掉选角后紧接着进图的第二次读取。[AssetService](../Mmo/src/Mmo.Server.Core/Base/AssetService.cs#L99) 的玩家加载门会合并同玩家的部分冷加载。这两个优化有明确收益。问题在于同一字段被不同对象持有，缺少一致的写入和读取路径。

| 数据 | 当前路径 | 风险与建议 |
|---|---|---|
| 等级、经验 | [场景升级](../Mmo/src/Mmo.Server.Scene/WorldScene.Combat.cs#L1034) 在达到阈值时减去本级经验。[Base.GainExp](../Mmo/src/Mmo.Server.Core/Base/BaseService.cs#L196) 累加增量并接受更大的等级，随后 [发布排行](../Mmo/src/Mmo.Server.Base/Program.cs#L266) 和 PlayerStats 读取另一份 PlayerData | [进图快照](../Mmo/src/Mmo.Server.Gateway/Rpc/SceneRpcClient.cs#L44) 不携带此前累计的本级经验。等级、榜单、装备门槛可能不一致。由 Base 统一解释总经验与本级经验，发布带版本的等级快照，Scene 只预测或消费确认结果 |
| 地图、位置 | [SavePosition](../Mmo/src/Mmo.Server.Core/Base/BaseService.cs#L215) 写专门的位置变更。同时 [UpsertPlayer](../Mmo/src/Mmo.Server.Data/MySqlDataWriter.cs#L36) 更新已有行时仍写 mapId、posX、posZ，而这些字段来自资产缓存 | 两条路径可能互相覆盖。像现有 SQL 把经验交给 UpdateProgress 那样，让位置只由位置命令写。进图目前调用 SpawnScatter，需分别定义新建、复活、重连和正常登录的出生规则 |
| 玩家档案和离线查询 | _recent 通过读取时判断过期，资产缓存靠 Unload 释放，加载门字典也会保留已访问的键 | 已过期与已释放是两件事。高频查资料、竞技场查对手、长期运行要观测驻留对象。增加容量上限、空闲回收和只读资料投影。带脏数据的缓存必须先确认持久化或交给可靠日志 |

建议让 Base 对同一玩家的可变长期状态只有一个写入入口，分开角色进度、背包、位置等字段的写权限。读模型可复制，需标明版本和允许的滞后。跨区排行可短暂滞后，消费前的余额和持有物品需要由当前写入者确认。

### 5.2 六项隔离验证

使用 [DataService](../Mmo/src/Mmo.Server.Data/DataService.cs)、[DataWireConvert](../Mmo/src/Mmo.Server.Data/DataWire.cs#L91)、[RpcClient](../Mmo/src/Mmo.Shared/Rpc/RpcClient.cs#L289) 等实际实现。手工 FlushOnce 控制顺序，未启动后台定时线程。以下数据反映组合逻辑，不代表线上发生频率。

| 验证 | 实际观察 | 解释 |
|---|---|---|
| 模拟同一玩家扣 300 金币和获得物品的两条流水 | 送入 2 条不同 trace 的 AppendLog，同一轮只写出第 2 条 | [ForLog](../Mmo/src/Mmo.Server.Data/DataService.cs#L67) 的 Key 是玩家 ID。MergeKey 按类型与键合并，流水丢失发生在到达 MySQL 之前 |
| 角色入队后只改内存，不再入队 | 入队时 Coin=1000，写入器转换时读到 700 | ForPlayer 保存对象引用，入队时没有形成不可变快照。若设计为只写最终状态，需要在一致的读边界获取带版本快照 |
| 模拟一次写失败，随后写入更高进度 | 经验 100 首次失败并回队。200 降级直写返回 Ok。恢复刷批时，写入器成功收到的顺序为 **200 → 100** | [失败回队](../Mmo/src/Mmo.Server.Data/DataService.cs#L342) 与 [直写](../Mmo/src/Mmo.Server.Data/DataService.cs#L220) 可以交错。[UpdateProgress](../Mmo/src/Mmo.Server.Data/MySqlDataWriter.cs#L108) 未按版本比较。未实际执行数据库回档 |
| 按远程协议序列化角色变更 | 500 条为 25,011 B，1000 条为 50,512 B，1500 条为 76,512 B，2000 条为 102,512 B | 后两组本地编码被拒。RPC 请求正文上限 61,440 B，当前 DataService 仅限制一次最多 2000 个键。数据字段长度会改变分界点 |
| 共用下行实例，给两个玩家各放一个移动和战斗事件 | 首轮累计状态包 2、战斗包 2。再刷一次仍为 2、2 | 一次刷新处理全部玩家。结合宿主共用同一实例的代码，说明聚合没有按地图隔离。未声称复现错包 |
| 车道容量缩到 1，首个任务完成后再投另一键 | 新键被拒，lanes=1，rejected=1 | 空闲后仍保留车道。实际服务默认上限为 100,000 个键。绕开顺序由 RpcServer 的后续分支决定 |

### 5.3 优先修复数据写入模型

1. **事件与快照分队列。** 位置、可覆盖的资料快照按实体和字段保留最新版本。流水、扣款、发奖、删除等逐条持久化。用业务单号加分录序号唯一标识一笔流水，同一笔订单的扣款和发货必须能各自存在。现有 [item_log](../Mmo/sql/schema-m3.sql#L9) 的 traceId 是普通索引。
2. **写入带版本。** 为每个角色或独立数据域分配递增版本，写入不可变副本。数据库仅接受更高版本。删除也需要防止迟到的旧副本重新插入。降级直写与正常刷盘共用同一顺序和版本判断。只按经验数值比较会破坏正常升级、修正与回退。
3. **批次同时受字节和原子性约束。** 根据实际序列化字节数切批，给信封留空间。不可拆的一笔交易超限时单独处理，不能切断其事务边界。对确定性编码错误隔离并报警，临时 I/O 故障才用退避重试。当前大批次失败后可能反复回队，后续直写还会增加延迟。
4. **明确成功承诺。** 角色资产的关键变更、分录与操作结果在同一数据库事务提交。若希望保留异步写入，回包前至少持久化可恢复的操作记录，并明确告知玩家是否已最终到账。不要在角色锁或共享字典锁内等待远程 RPC。Base 仍是业务写入入口，Data 可作为执行事务的组件。

## 6　交易、奖励与六类玩法

### 6.1 交易的验收单位是一整笔业务

**固定价成交是本轮最先要处理的业务缺口。** [网关路由](../Mmo/src/Mmo.Server.Gateway/GatewayService.Global.cs#L80) 将购买交给 [AuctionBuyAsync](../Mmo/src/Mmo.Server.Global/TradeService.cs#L586)。该路径取得 Redis 锁，进入状态线程检查拍品，将其设为售出，并为双方创建邮件。沿这条调用链没有看到买家扣款或消费预先冻结金额的步骤。竞价路径则有独立的 [EscrowCoinAsync](../Mmo/src/Mmo.Server.Global/TradeService.cs#L554)。两条路径需要分别验收。

现有 [TestAuction](../Mmo/tools/GlobalTest/Program.cs#L1333) 验证重复购买、卖家收入和买家收到物品，缺少买家余额前后差。以测试中的 100 金币和 5% 税率为例，建议同时断言下表各项，并在服务重启后再查一次。

| 参与方 | 成交完成时的可核对结果 |
|---|---|
| 买家 | 可用金币净减少 100，收到唯一的物品领取权。领取前后不能同时保留未领附件和可用物品 |
| 卖家 | 拍品从托管转为已售，可领取 95 金币。把未领取收入和已领取余额合并核对，避免重复计算 |
| 税费 | 有明确记录的 5 金币消耗。买家净支出等于卖家净收入加税费 |
| 拍卖系统 | 同一个拍品只能产生一次有效成交，拍品状态、邮件和资产记录可通过同一业务单号关联 |

**竞价有值得复用的设计。** [AuctionBidAsync](../Mmo/src/Mmo.Server.Global/TradeService.cs#L447) 第一次进 actor 验价，离开后等待资产操作，再进 actor 校验最新状态。这样其他玩家可以继续出价。剩余风险是 actor 外 [SaveAuction](../Mmo/src/Mmo.Server.Global/GlobalShared.cs#L763) 没有用版本阻止旧快照覆盖新结果，保存失败也可能只增加计数。Redis 锁的临时互斥无法代替持久化成交条件。

建议用“预留拍品 → 确认扣款 → 确认成交与生成待发记录 → 幂等投递 → 对账”表示进度。若拍品与邮件在同库，可在一个本地事务内写入成交状态及唯一的邮件或待发记录。Base 的扣款用独立幂等单据。扣款响应丢失先按单号查结果，再决定是否退款。恢复任务从未完成记录继续，退款也按原业务单号去重。

**邮件附件在持久化中断开。** [NewMail](../Mmo/src/Mmo.Server.Global/TradeService.cs#L855) 在内存里保存 Coin、ItemTid、ItemNum、InstanceId。[表结构](../Mmo/sql/schema-m4.sql#L33) 有 attachment 列，但 [SaveMail](../Mmo/src/Mmo.Server.Global/GlobalShared.cs#L836) 和 [LoadMails](../Mmo/src/Mmo.Server.Global/GlobalShared.cs#L801) 的 SQL 都没包含附件，也未见启动时从其他来源重建。按当前代码恢复后，未领邮件可能仍有标题却没有金币或物品。修复时用带格式版本的附件或独立明细表持久化，覆盖“成交后未领即重启”和“领取入账后写邮件状态前重启”两种时序。对已有数据先核对成交和领取记录，避免直接批量重发。

**启动恢复同样影响交易。** [Trade 启动加载](../Mmo/src/Mmo.Server.Global/TradeService.cs#L66) 按加载到的最大 ID 决定后续编号。[GlobalDb](../Mmo/src/Mmo.Server.Global/GlobalShared.cs#L723) 当前按 ID 倒序加载最近 20,000 条拍卖、50,000 封邮件，未按未结算或未领取完整加载。超出窗口的有效记录可能从内存视图中消失。先恢复全部未完成业务，再分页加载历史。必需数据查询失败时保持未就绪，不能用空集合推导下一批业务编号。

### 6.2 其他服务的检查重点

| 服务 | 可以保留 | 先解决什么 |
|---|---|---|
| [Activity](../Mmo/src/Mmo.Server.ActivityHost/ActivityService.cs#L69) | 每日标记拦截重复领取，本版发送失败会尝试撤销标记 | GrantAsync 仍用 PostAsync。发送完不代表到账，金币与物品部分成功时不能只撤标记。以玩家、活动、业务日形成唯一奖励单 |
| [Shop](../Mmo/src/Mmo.Server.ShopHost/ShopService.cs#L83) | 扣款、发货、退款各有处理分支 | [限购查询](../Mmo/src/Mmo.Server.ShopHost/ShopDb.cs#L31) 异常会返回 0。先查总数、后写订单也无法跨实例保住上限。用每日计数条件更新与订单预留，发货失败恢复额度。退款确认后再提示已退款 |
| [Life](../Mmo/src/Mmo.Server.LifeHost/LifeService.cs#L82) | 写入失败后重查拥有记录，减少误补偿 | 扣券、解锁、补券分散在不同提交中。保留扣券流水及解锁状态，重试时只执行缺失阶段 |
| [Battle](../Mmo/src/Mmo.Server.BattleHost/BattleService.cs#L112) | [挑战次数条件更新和积分事务](../Mmo/src/Mmo.Server.BattleHost/BattleDb.cs#L94) 适合并发写 | 先扣次数后查双方属性，依赖失败需定义是否返还。胜场奖励重试须沿用同一奖励 ID。对手列表逐个查询 Base 可改批量读取 |
| [Dungeon](../Mmo/src/Mmo.Server.DungeonHost/DungeonService.cs#L121) | 用次数约束结算，失败尝试撤回结算标记 | 需要一场挑战对应一个完成凭据。金币成功而经验失败时按分项恢复。当前返回 MapId 不能证明已经创建实例并由场景确认通关 |
| [Home](../Mmo/src/Mmo.Server.HomeHost/HomeService.cs#L72) | 家具布局与角色资料分开。读取布局时允许展示资料降级 | 把首次摆放、经验和等级变更放进同一事务，防止家具已保存但经验丢失。拜访只读路径避免加载整份角色资产 |
| [Center](../Mmo/src/Mmo.Server.Global/CenterService.cs#L250) | 关系变更集中处理，公会名单同步给 Chat，成员资料可批量补齐 | 关系变更与外部写库失败要有恢复路径。按公会版本同步，接收端发现缺口时重取名单 |
| [Chat](../Mmo/src/Mmo.Server.Global/ChatService.cs#L467) | 世界和场景按网关广播，私聊和公会按目标分组。历史、去重、限频与网络投递分离 | 发言成功、进入投递队列和对端接收要分别统计。对私聊、公告和短期世界聊天分别定义历史保留与离线补拉。不要让慢网关长期占用唯一 [ChatEgress 消费者](../Mmo/src/Mmo.Server.Global/ChatSupport.cs#L468) |

**场景拾取也属于资产交易。** [HandlePickup](../Mmo/src/Mmo.Server.Scene/WorldScene.Combat.cs#L648) 移除掉落并触发回调，[SceneHost](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L113) 把 AddItem 交给 BaseEgress。当前成功推送没有等待入包确认。Scene 发出的 InstanceId 也没有直接被 [Base.AddItem](../Mmo/src/Mmo.Server.Base/Program.cs#L237) 用作入包实例 ID，[PlayerData](../Mmo/src/Mmo.Game/Items/PlayerData.cs#L128) 会生成物品编号，还可能发生堆叠。建议区分掉落实体 ID、拾取业务 ID 和最终背包实例 ID。由 looper 先将掉落转为待领取，异步确认后回投场景，失败时恢复领取权或投递可查的补发记录。避免在地图线程上等待网络。

## 7　分线、移动网络与恢复

### 7.1 跨网关重连需要一个唯一裁决点

最近修复已把账号传给 [Base 选角校验](../Mmo/src/Mmo.Server.Core/Base/BaseService.cs#L107)，[Sessions.Remove](../Mmo/src/Mmo.Server.Gateway/Session/Sessions.cs#L235) 按会话条件删除，降低了同进程顶号误删风险。[WorldScene.HandleEnter](../Mmo/src/Mmo.Server.Scene/WorldScene.cs#L188) 对已存在角色复用 WorldId。这些保护各有作用范围。

[网关同图重进](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L389) 可能使用精简快照并再次请求 Line。若返回另一条线，新线没有旧实体可复用。[SceneHost.Resolve](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L269) 遇到未知键还会回退到第一条线。当前会话内显式换图有拒绝分支，不能把多地图部署理解为已有完整换图协议。

建议用玩家 ID 对应的归属记录保存 `GatewayId、SessionEpoch、SceneKey、SceneEpoch、LeaseUntil`。写入者需要校验版本，避免旧会话继续产生效果。服务职责可按现有 Base 分片或独立目录实现，无需先增加进程。

| 手机从网络 A 切到网络 B | 正确行为 | 验证方式 |
|---|---|---|
| 旧连接仍可能存活，新网关接管 | 原子递增会话版本，先尝试复用原地图线，更新推送目的地 | 同一角色同时最多一个有效输入来源，WorldId 在同线续接时保持一致 |
| 旧网关迟到的 Leave、Touch、Offline、SavePosition 抵达 | Scene 和 Base 对旧版本拒绝写入。旧路由不能清除新路由 | 人为延后旧进程的异步清理，确认新连接仍能移动、收包和读到正确资料 |
| 原线失联 | 先确认旧实例写入权失效，再按检查点或明确的安全出生规则恢复 | 明确哪些状态允许回到上次检查点，哪些资产必须精确恢复。不把未知 SceneKey 自动发给第一张图 |
| 视野基线丢失或发生跨线 | 发送带地图代次和帧号的新基线，丢弃上一代迟到的增量 | 断线恢复后对照场景权威实体集合，检查幽灵实体、缺失实体和旧坐标回跳 |

[Gateway.Kick](../Mmo/src/Mmo.Server.Gateway/GatewayService.cs#L794) 自身会通知 Base 离线，[Scene 离场](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L118) 还会保存位置并再次通知离线。建议给一次离场定义唯一负责方和可重复执行的结束操作。当前 [SceneHost 停服](../Mmo/src/Mmo.Server.SceneHost/Program.cs#L255) 关闭 RPC、调度器和下行，未看到显式排空 BaseEgress。计划停服时先停止分配，等待关键操作持久化，再停止传输和进程。异常退出仍需靠持久化记录恢复。

### 7.2 端到端体验如何量化

目标 20 Hz 对应一轮 50 ms。移动合并约 50 ms，部分广播和聚合约每 2 帧一次，网络发送又有独立切批窗口。各窗口可能重叠，也可能因排队错过一次。不能把这些常量相加后当成实测响应时间。

建议分开看本人输入确认、旁观者看到变化和角色资产最终到账。对第一类记录“客户端发送 → 网关收包 → 会话开始处理 → 场景 Pump → 技能确认或移动生效 → 客户端应用”。对第二类多记录 AOI 样本年龄、基线修复次数和每连接实际字节。对第三类记录从业务受理到数据库承诺和客户端可查询的时间。

[历史性能记录](性能优化总账.md) 中，单机单线、1800 人、2400 怪、50% 战斗机器人时帧耗时约 43～47 ms，场景到网关约 212 Mbps。按 50 ms 预算只剩 3～7 ms。这个结果能说明当时该负载下余量有限，无法推算当前版本的单区容量、手机端流量或同屏能力。下一轮要同时给出帧耗时 P95/P99、队列最老年龄、降频和丢弃比例、终端上下行、GC 暂停以及玩家实际看到的更新间隔。

## 8　Redis、服务发现和部署

### 8.1 现有发现机制支持到哪一步

- **实例过期。** [RedisServiceRegistry.Publish](../Mmo/src/Mmo.Shared/Redis/RedisHub.cs#L222) 每约 5 秒向服务名对应的 Hash 写入一个实例字段，并给整个键续 15 秒 TTL。若 gateway-a 异常退出而 gateway-b 继续续期，a 的旧字段有机会长期存在。[TryResolve](../Mmo/src/Mmo.Shared/Redis/RedisHub.cs#L242) 按负载选择，未按实例最后心跳过滤。应为每实例独立设租约，或在有序集合中写截止时间，解析时排除过期实例。优雅注销和异常消失都要验证。
- **地址与区服隔离。** [Launcher](../Mmo/src/Mmo.Server.Launcher/Launcher.cs#L80) 可为回推读取 MMO_ADVERTISE_HOST，但网关注册仍写 127.0.0.1。[RpcServer.Start](../Mmo/src/Mmo.Shared/Rpc/RpcProtocol.cs#L421) 同样如此。单机开发可用，异机或手机连接需要分别配置玩家可达地址、内网 RPC 地址和监听地址。共用 Redis 时，服务目录、本区排行榜、锁键都要包含环境和区号。只有明确跨区的榜单使用跨区命名。
- **依赖失效。** [RedisBus.RequireAvailable](../Mmo/src/Mmo.Shared/Redis/RedisHub.cs#L92) 是启动依赖。运行中发现失败可回到 [静态目录](../Mmo/src/Mmo.Shared/Rpc/ServiceCatalog.cs)，RedisLock 在不可用时存在放行分支。两者需要分开决策。只读发现可使用最近健康端点，交易写入必须有数据库条件更新或唯一所有者裁决，无法确认时暂缓成交。
- **连接复用。** RpcClient.For 按服务名缓存客户端，活跃连接会持续复用。发现只在建连时生效。新加实例不会自动接走已有连接上的一半流量。无状态查询可用多个健康端点，角色写入则按分片定向，不能让同一角色随机落到两台缓存各自独立的 Base。

### 8.2 排行和缓存降级

[RankWriter.Publish](../Mmo/src/Mmo.Shared/Redis/RedisHub.cs#L356) 从 Base 热路径同步更新本区及跨区榜单。排行榜是可重建的读模型，Redis 抖动不应直接延长资产调用。建议在资产提交后发送带版本的排行变更，按玩家合并最新值并异步写入，支持定期重建和滞后告警。缓存失效时要区分“没有排名”和“暂时读不到”。目前 [RankTopMemory](../Mmo/src/Mmo.Server.Global/CenterService.cs#L1131) 返回成功空列表，容易掩盖故障。

### 8.3 工程交付与可观测性

[开发脚本](../Mmo/scripts/dev-stack.ps1#L36) 与 [Dockerfile](../Mmo/deploy/Dockerfile#L17)、[Compose](../Mmo/deploy/docker-compose.yml#L23) 的覆盖范围不同。后两者以 Launcher 为主，不能作为 15 服务完整部署已经验证的证据。建议从一份部署清单生成各环境配置，检查数据库迁移、注册端点可达性、配置版本和服务就绪状态。保留场景帧分段、RPC 队列和推送统计，优先补以下观测。

| 关注面 | 首选指标 | 看到异常先查什么 |
|---|---|---|
| 网关体验 | 会话入队等待 P95/P99、最老命令年龄、发送队列字节、慢连接断开、重连耗时 | 慢业务阻塞会话、网络拥塞、重绑版本 |
| 场景 | 每 looper 和每地图的帧耗时分位数、超预算比例、Pump 积压、每玩家观察者数、按消息号的丢弃 | 热点地图、聚合成本、错过采样、发送分片积压 |
| RPC | 分方法排队、执行、等发送锁和等响应的耗时，车道 0 占比，rejected、413、超时后完成数 | 是排队、慢 SQL、超大包还是连接异常 |
| 资产 | 未完成单据数量和最老年龄、失败回队次数、每批字节和提交时间、重复入账和对账差异 | 有无旧版本覆盖、同一操作重复执行、遗漏附件和流水 |
| 发现与恢复 | 过期实例数、无效路由次数、恢复耗时、旧会话写入拒绝数、排行落后时长 | 注册残留、分区不一致、数据库或 Redis 抖动 |

修正一处已有统计口径。[DataService.FlushOnce](../Mmo/src/Mmo.Server.Data/DataService.cs#L340) 将 _drain.Count 赋给 _lastFlushMs，Stats 又用毫秒展示。应把条数、编码字节和真实耗时分开记录。按角色或订单定位时用结构化日志串起会话代次、SceneKey、业务单号和各跳请求号，避免把每个玩家 ID 作为指标维度。

## 9　建议的迭代与验收清单

| 顺序 | 交付目标 | 关键验证 |
|---|---|---|
| 1．交易与数据 | 先补失败用例，修固定价扣款、邮件附件恢复、流水与快照分离、写入版本、按字节切批 | 用[请求清单](Mmo真实请求跟读清单.md) E02、W01～W03、I03～I05。买家扣款后断开、发货后响应丢失、未读邮件重启。核对双方余额、物品、税费、邮件及流水，差额为零 |
| 2．实时世界和连接 | 每图独立聚合，接管记录有版本，明确重连和正常出生规则，处理发送短写 | A06～A08、S02～S05、Z01。两图使用不同节拍和有标记的数据，切网时迟到旧离场消息。检查错图、错帧、重复实体、丢失掉落和视野恢复 |
| 3．RPC 和恢复 | 压力下保持有序，实例级租约，连接代次，统一业务截止时间，停服先排空关键操作 | 用很小的车道上限验证拒绝后仍有序。非优雅退出一台网关、暂停 Redis、模拟慢 Data 后恢复。检查过期实例摘除、超时后查单、积压最终清空 |
| 4．压测后决定拆分 | 分场景确定可承载负载和安全余量 | 独立机器分别跑均匀分布、主城聚集、团战、开服签到、双网关重连。固定硬件、版本、机器人行为、运行时长，比较相同延迟和丢弃目标下的可持续负载 |

**暂缓的优化。** 只有在跟踪数据表明某一跳占主导时才增加该跳的并发度。多数情况下，先把大包、同步等待和重复查询移出热路径，比单纯增大线程池或队列上限更容易验证。若单张地图已经超过预算，再考虑玩法分线、兴趣范围调整或空间分区，最后才评估跨分区实时交互所需的复杂度。

## 10　本轮验证范围与复现

- 使用仓库指定的 SDK 10.0.401 和已有依赖执行 Debug 构建，0 警告、0 错误。[SelfTest](../Mmo/tests/Mmo.SelfTest/Program.cs#L29) 通过 200 项、失败 0 项。测试覆盖协议、定序、AOI、定时器、战斗、聊天、装备等组件。
- 第 5 节的六个隔离探针引用本次编译的程序集，使用测试用的 IDataWriter 替代网络写入。没有启动真实 MySQL、Redis 或 15 个服务。超限试验使用实际请求编码方法，未发送网络包。双玩家试验为同一对象上的顺序调用，不是并发压测。
- 本轮未执行 GlobalTest、真实交易重启恢复、跨机流量与弱网压测。旧版本评审见[架构评估与改进建议](Mmo架构评估与改进建议.md)，业务调用顺序见[真实请求跟读清单](Mmo真实请求跟读清单.md)。此前结论有差异时以本报告标注的源码版本为准。

从 Mmo 目录运行本轮构建和组件测试。若是没有恢复过依赖的新工作区，先恢复依赖。

```powershell
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
dotnet build Mmo.sln --no-restore -c Debug -m:1 -nodeReuse:false /p:UseSharedCompilation=false -v:q
dotnet run --project tests/Mmo.SelfTest -c Debug --no-build
```

<details>
<summary>展开查看六项隔离验证使用的 C# 代码</summary>

使用启用隐式 using 的 .NET 8 控制台项目，引用 Mmo.Server.Data、Mmo.Server.Scene、Mmo.Game、Mmo.Shared、Mmo.Core 和仓库同版本 protobuf-net。探针仅输出观察值。它通过反射调用本版 RpcClient 的私有 Serialize 方法，若后续重构签名需同步调整。

```csharp
using Mmo.Game.Items;
using Mmo.Server.Data;
using Mmo.Shared.Rpc;
using Mmo.Shared.Messages;
using Mmo.Server.Scene;
using Mmo.Shared.Concurrency;
using ProtoBuf;
using System.Reflection;

var sink = new Sink();
var ds = new DataService("", sink);
ds.Enqueue(DataChange.ForLog(AssetLogEntry.Coin("t-1", 42, -300, "shop_buy")));
ds.Enqueue(DataChange.ForLog(AssetLogEntry.Item("t-2", 42, AssetOp.Gain, 777, 5004, 1, "shop_buy")));
ds.FlushOnce();
Console.WriteLine($"logs: submitted=2 written={sink.Seen.Count} traces={string.Join(",",sink.Seen.Select(x => x.Log.TraceId))}");
var p = new PlayerData { PlayerId=42, Coin=1000 };
ds.Enqueue(DataChange.ForPlayer(p));
p.Coin=700;
ds.FlushOnce();
Console.WriteLine($"snapshot: submittedCoin=1000 capturedCoin={sink.Seen[0].Player.Coin}");
sink.Fail=true;
ds.Enqueue(DataChange.ForProgress(42, 3, 100));
ds.FlushOnce();
sink.Fail=false;
var ack=ds.Enqueue(DataChange.ForProgress(42, 3, 200));
ds.FlushOnce();
Console.WriteLine($"progress: directAck={ack} successfulWriterOrder={string.Join(",",sink.Exp)} {ds.Stats}");

var rpc=RpcClient.For("data");
var encode=typeof(RpcClient).GetMethod("Serialize",BindingFlags.Instance|BindingFlags.NonPublic);
foreach (var size in new[]{500,1000,1500,2000}) {
 var wire=new DataBatchWire {Changes=Enumerable.Range(1,size).Select(id=>DataWireConvert.ToWire(DataChange.ForPlayer(new PlayerData{PlayerId=id,AccountId=id,Name="test"+id,Hp=100,Mp=50,Coin=1000,X=1.5f,Z=2.5f}))).ToArray()};
 using var ms=new MemoryStream();
 Serializer.Serialize(ms,wire);
 var payload=encode.Invoke(rpc,new object[]{wire,0}) as byte[];
 Console.WriteLine($"batch: count={size} bytes={ms.Length} max={RpcClient.MaxPayloadBytes} accepted={payload!=null}");
}
var down=new SceneDownlink();
down.StageMove(101,11,1,2,3);
down.StageMove(202,22,3,4,5);
down.StageCombat(101,new CombatEventWire{Kind=1,Amount=100});
down.StageCombat(202,new CombatEventWire{Kind=1,Amount=200});
down.FlushStates(20);
down.FlushCombat();
Console.WriteLine("shared downlink after first flush: "+ string.Join(" ",down.Stats.Split(' ').Where(s=>s.StartsWith("statePkts")||s.StartsWith("combatPkts"))));
down.FlushStates(22);
down.FlushCombat();
Console.WriteLine("after second flush (cumulative): "+ string.Join(" ",down.Stats.Split(' ').Where(s=>s.StartsWith("statePkts")||s.StartsWith("combatPkts"))));
var lanes=new OrderedLanes(maxLanes:1);
var done=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
lanes.Post(42,()=>{done.TrySetResult(true);return Task.CompletedTask;});
await done.Task;
await Task.Delay(100);
Console.WriteLine($"lanes: previous key finished, second key accepted={lanes.Post(43,()=>Task.CompletedTask)} {lanes.Stats}");
class Sink:IDataWriter {
 public List<DataChangeWire> Seen=new();
 public List<long> Exp=new();
 public bool Fail;
 public int Write(IReadOnlyList<DataChange> batch){
  if(Fail) throw new InvalidOperationException("simulated failure");
  Seen=batch.Select(DataWireConvert.ToWire).ToList();
  foreach(var c in batch) if(c.Kind==DataChangeKind.UpdateProgress) Exp.Add(c.Exp);
  return batch.Count;
 }
}
```

</details>
