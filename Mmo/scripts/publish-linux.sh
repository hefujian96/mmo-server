#!/usr/bin/env bash
# 发布 Linux 版本。
#
# 用法：
#   ./scripts/publish-linux.sh                 # 默认 linux-x64，框架依赖
#   ./scripts/publish-linux.sh linux-arm64     # 指定 RID
#   ./scripts/publish-linux.sh linux-x64 self  # 自包含（体积大，目标机免装运行时）
#
set -euo pipefail

cd "$(dirname "$0")/.."

RID="${1:-linux-x64}"
MODE="${2:-framework}"
OUT="out/${RID}-${MODE}"

SELF_CONTAINED=false
if [[ "$MODE" == "self" ]]; then
  SELF_CONTAINED=true
fi

echo "==> 发布 $RID（self-contained=$SELF_CONTAINED）到 $OUT"

dotnet publish src/Mmo.Server.Launcher/Mmo.Server.Launcher.csproj \
  -c Release \
  -r "$RID" \
  --self-contained "$SELF_CONTAINED" \
  -o "$OUT"

# server.json 已经被 csproj 设为 CopyToPublishDirectory，这里只做兜底
if [[ ! -f "$OUT/server.json" ]]; then
  cp server.json "$OUT/" || true
fi

chmod +x "$OUT/Mmo.Server.Launcher" 2>/dev/null || true

echo
echo "==> 完成：$OUT"
echo "    启动： cd $OUT && ./Mmo.Server.Launcher"
echo "    或：   dotnet $OUT/Mmo.Server.Launcher.dll"
