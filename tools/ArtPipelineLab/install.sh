#!/bin/sh
set -eu

ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
PROJECT="$ROOT/tools/ArtPipelineLab/ArtPipelineLab.csproj"
PUBLISH="$ROOT/tools/ArtPipelineLab/publish"

if [ "$(uname -s)" != "Darwin" ]; then
  echo "ArtPipelineLab 安装包目前只支持 macOS。" >&2
  exit 1
fi

RID=osx-arm64
dotnet publish "$PROJECT" -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o "$PUBLISH"
chmod +x "$ROOT/tools/ArtPipelineLab/start.sh" "$ROOT/tools/ArtPipelineLab/stop.sh"
echo "已安装到 $PUBLISH"
