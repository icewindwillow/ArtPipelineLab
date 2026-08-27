#!/bin/sh
set -eu

ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
PUBLISH="$ROOT/tools/ArtPipelineLab/publish"
PIDFILE="$ROOT/Library/ArtPipeline/artpipelinelab.pid"
mkdir -p "$(dirname "$PIDFILE")"

if [ ! -x "$PUBLISH/ArtPipelineLab" ]; then
  echo "尚未安装发布包，请先运行 ./tools/ArtPipelineLab/install.sh" >&2
  exit 1
fi
if [ -f "$PIDFILE" ] && kill -0 "$(cat "$PIDFILE")" 2>/dev/null; then
  echo "ArtPipelineLab 已在运行：http://127.0.0.1:5182"
  exit 0
fi

cd "$ROOT"
nohup "$PUBLISH/ArtPipelineLab" > "$ROOT/Library/ArtPipeline/artpipelinelab.log" 2>&1 &
echo $! > "$PIDFILE"
echo "ArtPipelineLab 已启动：http://127.0.0.1:5182"
