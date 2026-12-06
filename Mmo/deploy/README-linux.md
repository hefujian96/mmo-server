# Linux 部署与测试指南

> 目标：把 MmoLite 服务端跑在 Ubuntu 上，并用 Windows 上的 Bot 或本机 Bot 验证。
> **所有命令都以仓库根目录为起点**（即 `Mmo/` 的上一级）。

---

# 0. 前置检查

```bash
# 1) 系统架构（x64 / arm64 都要确认，后面 publish 的 RID 不一样）
uname -m

# 2) 是否已装 .NET
dotnet --list-sdks
```

| 情况 | 做法 |
|---|---|
| 有 **.NET 8 SDK** | 直接跳到第 1 步 |
| 只有 .NET 9/10 SDK | 也能编译（`TargetFramework` 是 net8.0，向下兼容） |
| 没有 .NET | 见下面「安装 .NET 8 SDK」 |

## 安装 .NET 8 SDK（Ubuntu 22.04 / 24.04）

```bash
sudo apt-get update
sudo apt-get install -y dotnet-sdk-8.0
dotnet --version        # 应输出 8.x
```

> 如果 `apt` 里没有这个包，用微软官方脚本：
> ```bash
> curl -sSL https://dot.net/v1/dotnet-install.sh | bash /dev/stdin --channel 8.0
> export PATH="$HOME/.dotnet:$PATH"
> ```

---

# 1. 把代码弄到虚拟机上

三种方式任选：

| 方式 | 命令 |
|---|---|
| **共享文件夹**（VMware/VirtualBox） | 挂载到 `/mnt/share` 后 `cp -r /mnt/share/Mmo ~/` |
| **git**（如果推到远端了） | `git clone <repo> && cd <repo>` |
| **scp** | 在 Windows 上 `scp -r Mmo user@vm:/home/user/` |

> ⚠️ **路径不要带中文**。这个项目在 Windows 上因为中文路径踩过两次坑
> （`mysqld` 起不来、`mysql` 客户端打不开 SQL 文件）。
> Linux 上虽然一般没事，但建议放 `~/mmo` 这种纯英文路径。

---

# 2. 装 MySQL 并建库

```bash
sudo apt-get install -y mysql-server
sudo systemctl start mysql

# 设置 root 密码为 123456（和 server.json 的默认连接串一致）
sudo mysql -e "ALTER USER 'root'@'localhost' IDENTIFIED WITH mysql_native_password BY '123456'; FLUSH PRIVILEGES;"

# 建库建表
mysql -h127.0.0.1 -P3306 -uroot -p123456 --default-character-set=utf8mb4 < sql/schema.sql

# 验证
mysql -h127.0.0.1 -P3306 -uroot -p123456 -e "SHOW TABLES FROM mmo;"
```

> MySQL 与 Redis 都是**硬依赖**：进程启动时会自检，连不上直接退出（退出码 1），
> 不提供文件存储或内存持久化兜底。

---

# 3. 编译

```bash
cd Mmo

# 第一次会联网还原 NuGet 包（protobuf-net / MySqlConnector）
dotnet build Mmo.sln -c Release
```

**注意用 `Mmo.sln`，不要用 `Mmo.slnx`**：
`.slnx` 是 .NET 9+ SDK 才支持的新格式，.NET 8 SDK 识别不了。
两个文件内容等价，`.sln` 兼容性更好。

> 如果你的机器**也离线**：项目根目录有个 `nuget.config.example`，
> 把它复制成 `nuget.config` 会清空包源（仅适用于包已在本机缓存的情况）。
> 正常有网环境**不要**这个文件。

---

# 4. 启动

```bash
# 方式 A：dotnet run（前台，适合调试）
dotnet run --project src/Mmo.Server.Launcher -c Release

# 方式 B：直接跑编译产物
cd src/Mmo.Server.Launcher/bin/Release/net8.0
./Mmo.Server.Launcher        # 或者在别处 dotnet Mmo.Server.Launcher.dll
```

**期望看到的日志**：

```
[config] 载入 .../server.json
[store] 使用 MySQL：127.0.0.1:3306/mmo user=root
[sched] scene 1(map1-line0) → looper-0
[http] login server on 0.0.0.0:8080
网关 :7001  HTTP :8080  场景: map1-line0 looper=2 fps=20  存储=mysql
================ 启动完成 ================
[gateway] listening on 0.0.0.0:7001
[shutdown] 已注册 SIGTERM（Linux kill / systemd / docker stop）
```

---

# 5. 验证（三种方式，从简到全）

## 5.1 最快：curl 打健康检查

```bash
curl -s http://127.0.0.1:8080/health
# {"ok":true,"accounts":0,"players":0,"uptimeSec":5}
```

## 5.2 登录链路

```bash
curl -s -X POST http://127.0.0.1:8080/login \
     -H 'Content-Type: application/json' -d '{"name":"linuxtest"}'
# {"code":0,"accountId":1,"name":"linuxtest","token":"1.1767....","created":true}

# 拿上一步的 token
curl -s -X POST http://127.0.0.1:8080/enter \
     -H 'Content-Type: application/json' -d '{"token":"<token>"}'
# {"code":0,"host":"127.0.0.1","port":7001}
```

## 5.3 完整：跑 Bot

```bash
cd src/Mmo.Bot/bin/Release/net8.0
./Mmo.Bot 8080 linuxbot 400 12 60
```

**期望**：

```
[bot] 登录成功 accountId=1
[bot] 选中角色 2(冒险者2)
[bot] 进场景 code=0 world=1000001 scene=1 pos=(...)
[bot] AOI 首帧：视野内 0 个实体
   错误          0
```

## 5.4 双客户端互见（最重要）

开两个终端各跑一个 Bot，**半径都设 60**，它们就会走进同一个视野：

```bash
# 终端 1
./Mmo.Bot 8080 a 300 15 60
# 终端 2（稍等一下再起）
./Mmo.Bot 8080 b 300 15 60
```

两边都应该看到 `EntityEnter ≥ 1` 和 `ResMoveTo > 0`。

> Windows 上的 Bot 也能连虚拟机的服务端：
> 把 `Mmo.Bot` 的参数里 IP 换成虚拟机 IP 即可（当前 Bot 写死了 `127.0.0.1`，
> 需要加一个 IP 参数 —— 见第 8 节「已知待办」）。

---

# 6. 自测（不需要服务端）

```bash
dotnet run --project tests/Mmo.SelfTest -c Release
```

期望：`通过 54 / 失败 0`，退出码 0。

---

# 7. 常驻部署

## 7.1 systemd

```bash
sudo mkdir -p /opt/mmolite
sudo cp -r src/Mmo.Server.Launcher/bin/Release/net8.0/* /opt/mmolite/
sudo cp server.json /opt/mmolite/

sudo useradd -r -s /usr/sbin/nologin mmo || true
sudo chown -R mmo:mmo /opt/mmolite

sudo cp deploy/mmo-server.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now mmo-server

systemctl status mmo-server
journalctl -u mmo-server -f          # 跟日志
```

**验证 SIGTERM 生效**（这是这次改动的核心）：

```bash
sudo systemctl stop mmo-server
journalctl -u mmo-server -n 20 | grep 关闭
# 应该看到：收到关闭信号（SIGTERM），开始关闭… / 正在关闭… / 关闭完成
```

> 如果**没看到**这几行，说明 SIGTERM 没被捕获，进程是被强杀的——数据可能没落盘。

## 7.2 Docker

```bash
docker compose -f deploy/docker-compose.yml up --build
```

包含 MySQL + 服务端，自动建库建表。

---

# 8. 已知待办（Linux 相关）

| # | 项 | 说明 |
|---|---|---|
| 1 | **Bot 只支持 `127.0.0.1`** | 要从 Windows 连虚拟机需要给 Bot 加 IP 参数 |
| 2 | 无 TLS / WebSocket | 接浏览器客户端时要加（用 Kestrel） |
| 3 | 缓冲未池化 | 连接数 > 5000 时再优化（`System.IO.Pipelines`） |
| 4 | 未做 24h 长稳 | M5 阶段做 |

---

# 9. 排错

| 现象 | 原因 | 解法 |
|---|---|---|
| `Couldn't find a valid ICU package` | 用了 alpine 且没设 InvariantGlobalization | 我们已在 `Directory.Build.props` 设了 `InvariantGlobalization=true`；若仍报错，加环境变量 `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` |
| 中文日志乱码 | locale 不是 UTF-8 | `export LANG=C.UTF-8` |
| `Access denied for user 'root'` | MySQL 密码不是 123456 | 改 `server.json` 的 `mySql`，或用 `MMO_MYSQL` 环境变量覆盖 |
| `Unable to connect ... MySQL` | 库没起 / 端口不对 / 密码错 | 进程会直接退出；看日志 `[store] MySQL 不可用：...` |
| `[redis] 不可用（...）` | Redis 没起 / 地址不对 | 进程会直接退出（退出码 1）；起 Redis 或改 `MMO_REDIS` |
| 端口被占用 | 7001/8080 已有进程 | `sudo lsof -i :7001`，或改 `server.json` |
| `dotnet: command not found` | PATH 没生效 | `export PATH="$HOME/.dotnet:$PATH"` 或重开终端 |
| 构建报 `NU1301` | 无网且无缓存 | 见第 3 节「离线机器」说明 |
