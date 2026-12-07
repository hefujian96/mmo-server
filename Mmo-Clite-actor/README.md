# Mmo-Clite-actor

本目录是 `../Mmo`（A 版：单写者 + 有序车道）的 **C-lite 升级副本**。
两套代码**独立**，互不影响；`../Mmo` 保持原样。

## C-lite 相对 A 版做了什么

| 能力 | `../Mmo`（A 版） | 本目录（C-lite） |
|---|---|---|
| 同 key 串行执行 | `OrderedLanes` | `ActorRuntime`（同一套语义，重命名为 actor） |
| Actor key | 仅 playerId | 任意 long：playerId / teamId / tradeId / channelId |
| 会话围栏 | 无 | **Epoch**：重连后旧会话在途消息直接丢弃 |
| 序号校验 | 无 | **Seq**：重复/回退丢弃，缺口计数（`gaps`） |
| 跨实体单向定序 | 无 | `RunAsync(key, epoch, job)`（chat 的频道 actor 已使用） |
| 观测 | `lanes=...` | `actors=... stale=... dupSeq=... gaps=...` |
| 聊天顺序 | 按玩家 | **世界频道全局串行**（频道 actor） |

关键文件：

| 文件 | 作用 |
|---|---|
| `src/Mmo.Shared/Concurrency/ActorRuntime.cs` | Actor 运行时（邮箱/围栏/序号/指标） |
| `src/Mmo.Shared/Rpc/RpcProtocol.cs` | `RpcEnvelope` 增加 `ActorKey/Epoch/Seq`；`RpcServer` 按 actor 派发 |
| `src/Mmo.Shared/Rpc/RpcClient.cs` | `CallAsync` 可携带 actor 上下文 |
| `src/Mmo.Server.Gateway/Session/Sessions.cs` | `Session.Epoch` / `NextSeq()` |
| `src/Mmo.Server.Gateway/Rpc/SceneRpcClient.cs` | 有序调用携带 epoch/seq |
| `src/Mmo.Server.Global/ChatService.cs` | 频道 actor（世界频道全局定序） |
| `tests/Mmo.SelfTest/Program.cs` | `TestActorRuntime`（11 条断言） |
| `../docs/架构-消息定序与Actor演进.md` | 设计与演进说明（仓库根目录 docs 由两套代码共用） |

## 构建 / 测试 / 压测

```powershell
cd Mmo-Clite-actor
dotnet build Mmo.sln -c Debug -m:1 -nodeReuse:false /p:UseSharedCompilation=false
dotnet run --project tests/Mmo.SelfTest -c Debug --no-build
.\scripts\dev-stack.ps1 -Tag clite        # 起全套进程
.\scripts\dev-stack.ps1 -Stop
```

压测（另开窗口）：

```powershell
$env:MMO_STRESS_COMBAT='40'
1..2 | % { Start-Process .\tools\Stress\bin\Debug\net8.0\Mmo.Stress.exe -ArgumentList @('8080','300','45','25',"c$($_)") }
```

> ⚠️ 端口与 `../Mmo` 相同（7001/7002/7201…/8080）：**不能和原工程同时启动**。
> 日志在 `.tmp\logs\<Tag>\`。

## 尚未覆盖（下一步）

1. **TradeActor**：交易/拍卖的跨玩家流程（当前靠 per-player 有序车道已消除同玩家的"先撤后下"，但多人竞拍还没有独立 actor 裁决）；
2. **TeamActor**：组队功能尚未实现，实现时按 `TeamActor(teamId)` 设计；
3. **下行按 shard 分车道**：场景下行批次目前走共享 actor（全局串行），量再涨需要按 shard 拆分；
4. **`stale`/`dupSeq`/`gaps` 接入监控告警**（现在只在 `LaneStats` 里）。
