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

- 只允许使用仓库 `Blender/` 下的正式 `.blend` 源文件。
- `Backups`、`Processed` 和 `AssetLibrary` 文件不能作为新的 Profile 源。
- 运行完整转换前必须完成只读审计，并由用户在网页中确认审计结果。
- `writeBackSource` 会创建备份；除非用户明确要求，不要绕过网页确认直接写回 Blender 源文件。
- 不要把服务绑定到 `0.0.0.0`；它设计为本机服务，默认只监听回环地址。

## 主要 API

- `GET /api/health`：检查 Blender、Unity 和 Unity Editor Bridge。
- `GET /api/profiles`：列出可用 Profile。
- `POST /api/jobs`：创建审计任务。
- `POST /api/jobs/{id}/run`：运行已批准任务。
- `GET /api/jobs/{id}/events`：读取任务事件流。
- `GET /api/jobs/{id}/result`：读取转换结果。

API 的具体请求体以 `Program.cs` 和网页 `wwwroot/app.js` 为准；修改接口时同步更新 `README.md`。
