# ArtPipelineLab（Blender → Unity 网页转换器）

这是 SimDM 的本地网页转换器。它由 `ArtPipelineLab` ASP.NET Core 服务提供网页界面和 API，读取仓库内的 `Blender/Pipeline/Profiles/*.json`，调用 Blender Python 管线，并通过 Unity Editor Bridge 写入 Unity 资产。

## 启动

在仓库根目录运行：

```sh
./tools/ArtPipelineLab/start.sh
```

默认地址是 `http://127.0.0.1:5182`。启动后先检查：

```sh
curl -fsS http://127.0.0.1:5182/api/health
```

## 停止

```sh
./tools/ArtPipelineLab/stop.sh
```

## 重要约束

- 由 Codex 直接启动 Blender 做手动测试或维护时，必须使用本机/提权执行权限；默认沙盒会使此 Mac 上的 Blender 5.2 在 Metal 后端探测阶段崩溃。不要用 `--gpu-backend` 规避，也不要用 `| head`、`| tail` 掩盖 Blender 的退出码或 `blender.crash.txt`。本服务自身应继续通过可见 Blender MCP，不得把桥接失败回退为后台进程。
- 只允许使用仓库 `Blender/` 下的正式 `.blend` 源文件。
- `Backups`、`Processed` 和 `AssetLibrary` 文件不能作为新的 Profile 源。
- 用户在网页点击“开始处理”后必须先完成只读审计：无问题时自动转换；有材质风险、阻断项或待决策项时暂停，先进行 AI 处理，再由用户确认转换。仅恢复历史任务不能自动批准或运行。
- `writeBackSource` 会创建备份；除非用户明确要求，不要绕过网页确认直接写回 Blender 源文件。
- 不要把服务绑定到 `0.0.0.0`；它设计为本机服务，默认只监听回环地址。
- 每次修复 ArtPipelineLab 或其 Blender/Unity 桥接流程，都必须在 `docs/修复报告/流水线/ArtPipelineLab_故障与修复记录.md` 的表格末尾追加一行，记录症状、根因、修复和验证。不要覆盖旧记录。
- 运行期任务和 AI 分析失败必须追加到 `Library/ArtPipeline/workbench-problems.jsonl`。该 JSONL 是可供程序和 AI 复盘的本机记录；工作台重启只能清空当前会话，不得删除它。

## LookDev 灯光与渲染回归约束

- Scene 中的 Blender 灯光必须保留：角色需要实时受光。验证 Scene、游戏 Scene 和 Prefab 使用同一套灯光颜色、位置、类型换算、烘焙策略与后处理约定；不要用删灯来“对齐”截图。
- Unity Linear 色彩空间下，LookDev PNG 必须先写入 sRGB RenderTexture 再 `EncodeToPNG`。自动曝光校准相对 Blender exposure 最多调整 ±0.5 EV，并拒绝白裁剪或 P90 亮度变差的候选。
- 外墙补光必须绑定稳定技术名的 physical shell 和明确的 `Wall_*` 接收器选择器，不能把补光扩散到整间室内；内侧原有灯光不得因外墙补光而被排除。
- 发光屏幕与饮料机外壳是两个材质职责：屏幕单独维护 Emission/Bloom，外壳保持不透明材质，不得把整台复用资产误标为 Emissive。
- 通用材质在单个房间发黑时，优先检查该房间的 Lightmap、Reflection Probe、环境/遮蔽贡献和网格法线；不要给共享材质名添加房间专用颜色补丁，只有源文件明确声明不同材质响应时才允许 Profile 覆盖。
- 烘焙前检查封闭网格有向体积；负体积表示朝内。只修复 Unity 派生网格或源构建器的面序，不用双面渲染掩盖法线问题；开放、非流形或嵌套网格必须留给人工复核。

## 主要 API

- `GET /api/health`：检查 Blender、Unity 和 Unity Editor Bridge。
- `GET /api/profiles`：列出可用 Profile。
- `POST /api/jobs`：创建审计任务。
- `POST /api/jobs/{id}/run`：运行已批准任务。
- `GET /api/jobs/{id}/events`：读取任务事件流。
- `GET /api/jobs/{id}/result`：读取转换结果。

API 的具体请求体以 `Program.cs` 和网页 `wwwroot/app.js` 为准；修改接口时同步更新 `README.md`。
