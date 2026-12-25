#!/usr/bin/env bash
set -euo pipefail
RID="${1:-$(dotnet --info | awk '/RID:/ {print $2; exit}')}"
OUT="${2:-artifacts/aot/server}"
echo "[dev-board] NativeAOT publish: RID=$RID OUT=$OUT"
dotnet publish src/DevBoard.Server -c Release -r "$RID" \
  -o "$OUT" \
  -p:PublishAot=true \
  -p:TrimmerSingleWarn=false \
  -p:IlcTreatWarningsAsErrors=true \
  -p:DebugType=none \
  -p:DebugSymbols=false
rm -rf "$OUT"/*.pdb "$OUT"/*.dSYM
echo "[dev-board] 产物：$OUT/dev-board$([ "$RID" = win-x64 ] && echo .exe || true)"
