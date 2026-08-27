# SimDM ArtPipelineLab

本地 Blender → Unity 网页转换器。它把 Blender 场景审计、Profile 驱动的资产导出、Unity 导入、Prefab/Edgar 输出和可选的房间私有光照提取串成一个可审核的流程。

## 安装

在 SimDM 仓库根目录执行：

```sh
./tools/ArtPipelineLab/install.sh
```

安装脚本会发布自包含的 macOS arm64 服务到 `tools/ArtPipelineLab/publish/`，不要求目标机器预装 .NET SDK。Blender 和 Unity 仍需安装，并且 Unity Editor Bridge 需要处于连接状态。

## 使用

```sh
./tools/ArtPipelineLab/start.sh
open http://127.0.0.1:5182
./tools/ArtPipelineLab/stop.sh
```

健康检查：

```sh
curl -fsS http://127.0.0.1:5182/api/health
```

成功响应中的 `ok` 应为 `true`；`blender`、`unity`、`unityEditorConnected` 和 `unityEditorAlive` 用于定位外部工具问题。

## 给 Codex 的识别说明

Codex 在仓库中看到本文件和同目录 `AGENTS.md` 后，应把本工具识别为“本地、Profile 驱动、需要人工批准的 Blender → Unity 转换器”。执行转换前：

1. 先确认服务健康。
2. 先创建或选择 Profile，并执行只读审计。
3. 把审计中的结构漂移、材质风险、缺失对象和输出范围展示给用户。
4. 只有用户确认后，才调用运行接口。
5. 完成后读取结果和日志，报告生成的 Prefab、Asset Library、贴图及备份路径。

不要把服务端口暴露到公网，也不要把任意绝对路径写入 Profile。所有 Profile 路径必须是仓库相对路径。

## 开发者构建

```sh
dotnet build tools/ArtPipelineLab/ArtPipelineLab.csproj
dotnet run --project tools/ArtPipelineLab/ArtPipelineLab.csproj
```

发布包默认面向 Apple Silicon：

```sh
dotnet publish tools/ArtPipelineLab/ArtPipelineLab.csproj \
  -c Release -r osx-arm64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o tools/ArtPipelineLab/publish
```

Intel Mac 请将 `osx-arm64` 改为 `osx-x64`，并重新发布。
