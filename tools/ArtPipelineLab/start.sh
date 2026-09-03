#!/bin/sh
set -eu

TOOL_WORKSPACE=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
REPOSITORY_ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../../../.." && pwd)
PUBLISH="$TOOL_WORKSPACE/tools/ArtPipelineLab/publish"
RELEASE_BINARY="$TOOL_WORKSPACE/tools/ArtPipelineLab/bin/Release/net8.0/osx-arm64/ArtPipelineLab"
DEBUG_BINARY="$TOOL_WORKSPACE/tools/ArtPipelineLab/bin/Debug/net8.0/ArtPipelineLab"
PIDFILE="$REPOSITORY_ROOT/Library/ArtPipeline/artpipelinelab.pid"
LOGFILE="$REPOSITORY_ROOT/Library/ArtPipeline/artpipelinelab.log"
URL="http://127.0.0.1:5182"
mkdir -p "$(dirname "$PIDFILE")"

if [ -f "$PIDFILE" ] && kill -0 "$(cat "$PIDFILE")" 2>/dev/null; then
  if curl -fsS "$URL/api/health" >/dev/null 2>&1; then
    echo "ArtPipelineLab 已在运行：$URL"
    exit 0
  fi
  # PID was reused or the previous process is wedged; don't block a fresh start.
  kill "$(cat "$PIDFILE")" 2>/dev/null || true
fi
rm -f "$PIDFILE"

cd "$REPOSITORY_ROOT"
if [ -x "$PUBLISH/ArtPipelineLab" ]; then
  COMMAND="$PUBLISH/ArtPipelineLab"
elif [ -x "$DEBUG_BINARY" ]; then
  COMMAND="$DEBUG_BINARY"
elif [ -x "$RELEASE_BINARY" ]; then
  COMMAND="$RELEASE_BINARY"
else
  echo "未找到已构建的服务，正在用本机 .NET SDK 构建…"
  dotnet build "$TOOL_WORKSPACE/tools/ArtPipelineLab/ArtPipelineLab.csproj" --nologo
  COMMAND="$DEBUG_BINARY"
fi
DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE=false nohup "$COMMAND" --urls "$URL" > "$LOGFILE" 2>&1 &
echo $! > "$PIDFILE"

# Give ASP.NET a short window to bind, and never claim success without proof.
READY=0
for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20 21 22 23 24 25 26 27 28 29 30; do
  if curl -fsS "$URL/api/health" >/dev/null 2>&1; then READY=1; break; fi
  sleep 0.2
done
if [ "$READY" -ne 1 ]; then
  echo "ArtPipelineLab 启动失败，未能通过 $URL/api/health。" >&2
  kill "$(cat "$PIDFILE")" 2>/dev/null || true
  rm -f "$PIDFILE"
  echo "请查看日志：$LOGFILE" >&2
  exit 1
fi
echo "ArtPipelineLab 已启动：$URL"
