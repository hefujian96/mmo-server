# ---------- 构建阶段 ----------
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# 先只拷 csproj，让 restore 层可以被缓存
COPY src/Mmo.Shared/Mmo.Shared.csproj            src/Mmo.Shared/
COPY src/Mmo.Core/Mmo.Core.csproj                src/Mmo.Core/
COPY src/Mmo.Game/Mmo.Game.csproj                src/Mmo.Game/
COPY src/Mmo.Server.Gateway/Mmo.Server.Gateway.csproj  src/Mmo.Server.Gateway/
COPY src/Mmo.Server.Core/Mmo.Server.Core.csproj        src/Mmo.Server.Core/
COPY src/Mmo.Server.Scene/Mmo.Server.Scene.csproj      src/Mmo.Server.Scene/
COPY src/Mmo.Server.Launcher/Mmo.Server.Launcher.csproj src/Mmo.Server.Launcher/
COPY src/Mmo.Bot/Mmo.Bot.csproj                  src/Mmo.Bot/
COPY tests/Mmo.SelfTest/Mmo.SelfTest.csproj      tests/Mmo.SelfTest/
COPY Directory.Build.props ./

RUN dotnet restore src/Mmo.Server.Launcher/Mmo.Server.Launcher.csproj

# 再拷源码
COPY . .

RUN dotnet publish src/Mmo.Server.Launcher/Mmo.Server.Launcher.csproj \
        -c Release -o /app --no-restore

# ---------- 运行阶段 ----------
FROM mcr.microsoft.com/dotnet/runtime:8.0 AS runtime
WORKDIR /app

# 非 root 运行
RUN useradd -r -s /usr/sbin/nologin mmo || true

COPY --from=build /app ./
RUN mkdir -p /app/data && chown -R mmo:mmo /app
USER mmo

EXPOSE 7001 8080

ENV DOTNET_TIEREDPGO=1 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 \
    LANG=C.UTF-8

# 默认配置指向 compose 里的 mysql 服务；可用 -e MMO_MYSQL=... 覆盖
ENV MMO_MYSQL="Server=mysql;Port=3306;User ID=root;Password=123456;Database=mmo;SslMode=None;AllowPublicKeyRetrieval=True;"

# docker stop 会发 SIGTERM（程序里已注册），30 秒内优雅退出
STOPSIGNAL SIGTERM

ENTRYPOINT ["dotnet", "Mmo.Server.Launcher.dll"]
