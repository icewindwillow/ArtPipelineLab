using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SimDM.ArtPipelineLab;

// A single boundary for launching Blender; no job ownership or approval decisions.
public sealed class BlenderPipelineClient(PipelinePaths paths, ProcessRunner processRunner)
{
    public async Task<int> RunAsync(IReadOnlyList<string> arguments, Action<string> log, CancellationToken token)
    {
        // Prefer the visible MCP session, but the Profile-selected source is
        // authoritative and the user explicitly allows a background fallback.
        if (await TryRunVisibleAsync(arguments, log, token)) return 0;
        log("[Blender] MCP 未连接，按授权回退到后台 Blender 执行。");
        return await processRunner.RunAsync(paths.BlenderExecutable, arguments, paths.RepositoryRoot, log, token);
    }

    private async Task<bool> TryRunVisibleAsync(IReadOnlyList<string> arguments, Action<string> log, CancellationToken token)
    {
        const int mcpPort = 9876;
        string? script = arguments.SkipWhile(arg => arg != "--python").Skip(1).FirstOrDefault();
        int separator = arguments.ToList().IndexOf("--");
        if (string.IsNullOrWhiteSpace(script) || separator < 0)
            throw new InvalidOperationException("Blender MCP 调用参数缺少 --python 脚本或 -- 分隔符。");
        string? source = arguments.FirstOrDefault(arg => arg.EndsWith(".blend", StringComparison.OrdinalIgnoreCase));
        string[] commandArgs = arguments.Skip(separator + 1).ToArray();
        var pythonArgv = new List<string> { script };
        pythonArgv.AddRange(commandArgs);
        string code = $"import bpy, sys\n" +
                      $"source = {JsonSerializer.Serialize(source ?? "")}\n" +
                      "if source and __import__('os').path.realpath(bpy.data.filepath or '') != __import__('os').path.realpath(source):\n" +
                      "    if getattr(bpy.data, 'is_dirty', False):\n" +
                      "        raise RuntimeError('可见 Blender 当前文件与任务源文件不一致，且当前文件有未保存修改。请先保存或放弃当前修改后重试。当前=' + (bpy.data.filepath or '<未保存>') + '；任务=' + source)\n" +
                      "    bpy.ops.wm.open_mainfile(filepath=source)\n" +
                      "    if __import__('os').path.realpath(bpy.data.filepath or '') != __import__('os').path.realpath(source):\n" +
                      "        raise RuntimeError('可见 Blender 未能切换到任务源文件：' + source)\n" +
                      $"sys.argv = {JsonSerializer.Serialize(pythonArgv)}\n" +
                      $"exec(compile(open({JsonSerializer.Serialize(script)}, encoding='utf-8').read(), {JsonSerializer.Serialize(script)}, 'exec'), {{'__name__':'__main__','__file__':{JsonSerializer.Serialize(script)}}})\n";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                log(attempt == 0
                    ? "[Blender] 使用已打开的可见 Blender 会话执行。"
                    : "[Blender] MCP 重连后重试可见会话。");
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", mcpPort, token);
                await using NetworkStream stream = client.GetStream();
                byte[] request = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "execute_code", @params = new { code } }));
                await stream.WriteAsync(request, token);
                await stream.FlushAsync(token);
                using var buffer = new MemoryStream();
                byte[] chunk = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(chunk, token)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    try
                    {
                        using (JsonDocument.Parse(buffer.ToArray()))
                            break;
                    }
                    catch (JsonException) { /* response is still arriving */ }
                }
                string response = Encoding.UTF8.GetString(buffer.ToArray());
                if (!TryParseVisibleResponse(response, out string? executionError))
                {
                    log(attempt == 0
                        ? "[Blender] MCP 返回空或不完整响应（可能正在切换 .blend），自动重连一次。"
                        : "[Blender] MCP 重连后仍无有效 JSON 响应，可见会话本次不可用。");
                    if (attempt == 0) await Task.Delay(300, token);
                    continue;
                }
                if (executionError is not null)
                    throw new InvalidOperationException(executionError);
                log("[Blender] 可见会话执行完成。");
                return true;
            }
            catch (SocketException ex)
            {
                if (attempt == 0)
                {
                    log("[Blender] MCP 首次连接失败，自动重连一次：" + ex.Message);
                    await Task.Delay(300, token);
                    continue;
                }
                log("[Blender] MCP 连接失败，可见会话本次不可用：" + ex.Message);
                return false;
            }
            catch (IOException ex)
            {
                if (attempt == 0)
                {
                    log("[Blender] MCP 首次读写中断，自动重连一次：" + ex.Message);
                    await Task.Delay(300, token);
                    continue;
                }
                log("[Blender] MCP 重连后读写仍中断，可见会话本次不可用：" + ex.Message);
                return false;
            }
        }
        return false;
    }

    internal static bool TryParseVisibleResponse(string response, out string? executionError)
    {
        executionError = null;
        if (string.IsNullOrWhiteSpace(response)) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(response);
            if (document.RootElement.TryGetProperty("status", out JsonElement status)
                && string.Equals(status.GetString(), "error", StringComparison.OrdinalIgnoreCase))
            {
                executionError = document.RootElement.TryGetProperty("message", out JsonElement message)
                    ? message.GetString() ?? "Blender MCP 执行失败。"
                    : "Blender MCP 执行失败。";
            }
            return true;
        }
        catch (JsonException) { return false; }
    }
}
