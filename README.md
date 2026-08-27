# ArtPipelineLab

本仓库是 SimDM 的 Blender → Unity 本地网页转换器。它提供 Profile 驱动的 Blender 场景审计、资产导出、Unity 导入、Prefab/Edgar 输出和可选的房间私有光照提取。

## Windows 快速开始

要求：Windows 10/11、.NET 8 SDK、Blender、Unity 6，以及目标 Unity 工程中的 Unity Editor Bridge。

在仓库根目录 PowerShell 执行：

```powershell
.\tools\ArtPipelineLab\install-windows.ps1
.\tools\ArtPipelineLab\start.ps1
Start-Process http://127.0.0.1:5182
```

停止：

```powershell
.\tools\ArtPipelineLab\stop.ps1
```

健康检查：`http://127.0.0.1:5182/api/health`

## 连接到 Unity 工程

转换器必须在 Unity 工程根目录启动，且该目录包含 `Assets/`、`Packages/`、`ProjectSettings/`。本仓库提供管线源码和示例 Profile；实际项目资产、场景和 Unity 包请放入目标 Unity 工程，不应提交到这个工具仓库。

## 安全和 Codex 使用约定

详见 `tools/ArtPipelineLab/AGENTS.md`。转换前应先健康检查、选择 Profile、执行只读审计，并在用户明确确认后运行写入流程。服务默认只监听 `127.0.0.1`，不要改成公网监听。

## 发布

Windows 自包含发布：

```powershell
.\tools\ArtPipelineLab\install-windows.ps1
```

Apple Silicon macOS：

```sh
./tools/ArtPipelineLab/install.sh
```

本项目采用 MIT License，见 `LICENSE`。
