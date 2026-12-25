#!/usr/bin/env bash
set -euo pipefail
RID="${1:-$(dotnet --info | awk '/RID:/ {print $2; exit}')}"
OUT="${2:-artifacts/aot/server}"
echo "[dev-board] NativeAOT publish: RID=$RID OUT=$OUT"

# appsettings.json 既是「默认模板」也是运行期配置（AI 设置页会写回它）：已有用户配置时不能被新构建覆盖。
KEEP=""
if [ -f "$OUT/appsettings.json" ]; then KEEP="$(mktemp)"; cp "$OUT/appsettings.json" "$KEEP"; fi

dotnet publish src/DevBoard.Server -c Release -r "$RID" \
  -o "$OUT" \
  -p:PublishAot=true \
  -p:TrimmerSingleWarn=false \
  -p:IlcTreatWarningsAsErrors=true \
  -p:DebugType=none \
  -p:DebugSymbols=false
rm -rf "$OUT"/*.pdb "$OUT"/*.dSYM

# 已有用户配置 → 保留原文件；新版默认模板另存 appsettings.example.json 供比对。
if [ -n "$KEEP" ] && [ -f "$KEEP" ]; then
  if ! cmp -s "$KEEP" "$OUT/appsettings.json"; then
    cp "$OUT/appsettings.json" "$OUT/appsettings.example.json"
    cp "$KEEP" "$OUT/appsettings.json"
    echo "[dev-board] 保留已有 appsettings.json；新版默认模板另存 appsettings.example.json"
  fi
  rm -f "$KEEP"
fi

echo "[dev-board] 产物：$OUT/dev-board$([ "$RID" = win-x64 ] && echo .exe || true)"
