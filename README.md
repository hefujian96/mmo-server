# MMO 分布式分区服务端

[![MMO CI](https://github.com/hefujian96/mmo-server/actions/workflows/mmo-ci.yml/badge.svg)](https://github.com/hefujian96/mmo-server/actions/workflows/mmo-ci.yml)
![.NET](https://img.shields.io/badge/.NET-8.0-512BD4)
![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux-lightgrey)

C# / .NET 8 · TCP + Protobuf · MySQL 8 · Redis · 15 类进程

面向 MMO 的分布式分区服务端：网关负责连接与路由，场景按地图与分线推进世界（20Hz 固定逻辑线程），Base 管理角色状态并生成资产变更，Data 在单个事务内落库；交易、聊天、活动、商城、副本、家园等玩法按进程独立部署，可单独扩容。

## 架构

```mermaid
flowchart LR
    C[客户端] -->|TCP 7001| GW[Gateway]
    GW -->|进场 / 移动 / 战斗| SC[SceneHost<br/>20Hz · 九宫格 AOI]
    GW -->|登录 / 背包 / 资产| BA[BaseHost]
    GW --> CE[CenterHost<br/>排行 / 公会]
    GW --> CH[ChatHost]
    GW --> TR[TradeHost]
    GW --> SH[ShopHost]
    GW --> AC[ActivityHost]
    GW --> BT[BattleHost]
    GW --> DG[DungeonHost]
    BA -->|资产命令| DA[DataHost]
    SC -->|资产命令| BA
    TR --> DA
    SH --> DA
    DA --> MY[(MySQL 8)]
    BA <--> RE[(Redis)]
    CE <--> RE
```

## 核心设计

- **分区与线程**：每条分线固定在一个逻辑线程上，20Hz 运行；帧内先处理消息，再结算战斗与九宫格 AOI。热点分线可独占线程，普通分线共享线程。
- **RPC**：自研二进制 RPC（112 个方法、163 条消息），支持按角色保序、并发上限与排队超时；网关携带会话纪元，旧会话的写请求会被拒绝。
- **资产一致性**：资产命令幂等（命令号 + 回执），并发扣款使用 MySQL 行锁与收据；结果未知时按原命令号查询。`sql/audit-assets.sql` 校验重复、缺失与金额差异。
- **交易**：拍卖竞价冻结、退款与成交款在同一事务内完成；交易服重启后按原单号恢复，重复请求不会重复扣款。
- **场景**：九宫格 AOI、技能施放与战斗结算、掉落拾取先占位后入包、断线重连恢复。
- **恢复能力**：发奖单按指数退避重试与查单；SceneHost 停服排空出口；已通过 MySQL 行锁、进程终止、Redis 断连与双网关故障注入验证。

## 服务清单

| 服务 | 端口 | 职责 |
|---|---:|---|
| Gateway (Launcher) | 7001 / 7002 | 客户端接入、连接管理、按会话路由 |
| LoginHost | 8080 | HTTP 登录、账号与令牌 |
| BaseHost | 7201 | 角色状态、背包、资产变更、缓存 |
| SceneHost | 7202 | 场景逻辑、AOI、战斗、掉落 |
| DataHost | 7203 | 事务落库、位置批写、收据 |
| CenterHost | 7204 | 排行榜、公会、跨服 |
| TradeHost | 7205 | 拍卖、竞价、邮件 |
| ChatHost | 7206 | 世界 / 私聊 / 公会频道 |
| LineHost | 7207 | 分线注册与分配 |
| ActivityHost | 7209 | 签到、活动、任务 |
| ShopHost | 7210 | 商城、限购、发货 |
| LifeHost | 7211 | 生活技能、解锁 |
| BattleHost | 7212 | 战斗校验与结算 |
| DungeonHost | 7213 | 副本匹配与推进 |
| HomeHost | 7214 | 家园 |

## 快速开始

依赖：.NET SDK（见 `Mmo/global.json`）、MySQL 8、Redis。

```bash
# 1. 建库并按顺序应用迁移（m3 → m25）
mysql -uroot -p -e "CREATE DATABASE mmo DEFAULT CHARSET utf8mb4"
mysql -uroot -p mmo < Mmo/sql/schema.sql
for i in $(seq 3 25); do mysql -uroot -p mmo < Mmo/sql/schema-m$i.sql; done

# 2. 配置连接串
export MMO_MYSQL="Server=127.0.0.1;Port=3306;User ID=root;Password=***;Database=mmo;SslMode=None"
export MMO_REDIS="127.0.0.1:6379"

# 3. 构建
dotnet build Mmo/Mmo.sln -c Release

# 4. 启动 15 个进程（Windows PowerShell）
powershell -NoProfile -File Mmo/scripts/dev-stack.ps1 -Tag p0
# 停止：powershell -NoProfile -File Mmo/scripts/dev-stack.ps1 -Stop
```

## 测试

```bash
# 单元 / 进程内自测（346 项）
dotnet Mmo/tests/Mmo.SelfTest/bin/Release/net8.0/Mmo.SelfTest.dll

# 隔离回归：自建临时 MySQL + Redis + 15 进程 + 资产对账
powershell -NoProfile -File Mmo/scripts/test-isolated.ps1 -Smoke

# 全栈在线压测（每档 60 秒，升档保留连接）
powershell -NoProfile -File Mmo/scripts/test-isolated.ps1 `
  -SkipRank -OnlineSteps '1000,2000,3000,4000,5000' -OnlineRamp 40 -OnlineHoldSeconds 60
```

## 压测结果（单机，2026-12）

| 场景 | 结果 |
|---|---|
| 单场景单线程 | 默认配置 2,500 人、调优配置 2,750 人通过「慢帧（>50ms）≤1%」 |
| 全栈四线 5,000 在线 | 慢帧 0.07%，业务 0 失败 0 超时；位置全部落库、对账 0 差异 |
| 下行优化（推送分片 4→8） | 场景→网关 P99 778ms → 64ms，业务 P99 238ms → 57ms，队列峰值 192 → 45 |

> 边界：单网关四线的健康容量约 3,000 在线，4,000 是拐点；5,000 需 8 个推送分片。严格「全程零丢弃」（含升档）与 8 小时长稳仍在验证中。

## 目录结构

```
Mmo/
├── src/                  # 15 类服务进程
├── shared/               # 协议、RPC、消息、工具
├── tests/Mmo.SelfTest/   # 自测与容量测试
├── tools/                # GlobalTest、WriteLoad、PathCapacity、Stress
├── sql/                  # schema + m3..m25 增量迁移 + 对账脚本
└── scripts/              # dev-stack / test-isolated / measure-online
docs/                     # 项目现状、四阶段优化与交接
.github/workflows/        # CI：构建 + 自测 + 隔离回归 + 全栈 GlobalTest
```

## CI

每次推送或 PR 修改 `Mmo/` 时，GitHub Actions 在 Windows 执行机构建 Release、运行普通自测、隔离库回归与 15 进程 GlobalTest，失败时保留日志工件（`mmo-logs-*`）。

## 文档

- [项目现状](docs/项目现状.md)
- [四阶段优化与交接](docs/MMO四阶段优化与交接.md)

## 说明

个人学习与技术验证项目，用于展示分布式分区 MMO 服务端的架构设计与工程实践，不含任何商业资源。
