#!/bin/sh
set -eu

REPOSITORY_ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../../../.." && pwd)
PIDFILE="$REPOSITORY_ROOT/Library/ArtPipeline/artpipelinelab.pid"
if [ ! -f "$PIDFILE" ]; then
  echo "ArtPipelineLab 当前没有由启动脚本管理的进程。"
  exit 0
fi
PID=$(cat "$PIDFILE")
if kill -0 "$PID" 2>/dev/null; then kill "$PID"; fi
rm -f "$PIDFILE"
echo "ArtPipelineLab 已停止。"
