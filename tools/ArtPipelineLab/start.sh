#!/bin/sh
set -eu

ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
PUBLISH="$ROOT/tools/ArtPipelineLab/publish"
RELEASE_BINARY="$ROOT/tools/ArtPipelineLab/bin/Release/net8.0/osx-arm64/ArtPipelineLab"
DEBUG_BINARY="$ROOT/tools/ArtPipelineLab/bin/Debug/net8.0/ArtPipelineLab"
PIDFILE="$ROOT/Library/ArtPipeline/artpipelinelab.pid"
mkdir -p "$(dirname "$PIDFILE")"

if [ -f "$PIDFILE" ] && kill -0 "$(cat "$PIDFILE")" 2>/dev/null; then
  echo "ArtPipelineLab 已在运行：http://127.0.0.1:5182"
  exit 0
fi

cd "$ROOT"
if [ -x "$PUBLISH/ArtPipelineLab" ]; then
  COMMAND="$PUBLISH/ArtPipelineLab"
elif [ -x "$DEBUG_BINARY" ]; then
  COMMAND="$DEBUG_BINARY"
elif [ -x "$RELEASE_BINARY" ]; then
  COMMAND="$RELEASE_BINARY"
else
  echo "未找到已构建的服务，正在用本机 .NET SDK 构建…"
  dotnet build "$ROOT/tools/ArtPipelineLab/ArtPipelineLab.csproj" --nologo
  COMMAND="$DEBUG_BINARY"
fi
nohup "$COMMAND" > "$ROOT/Library/ArtPipeline/artpipelinelab.log" 2>&1 &
echo $! > "$PIDFILE"
echo "ArtPipelineLab 已启动：http://127.0.0.1:5182"
