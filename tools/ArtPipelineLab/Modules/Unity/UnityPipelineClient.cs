using System.Diagnostics;
using System.Text.Json;

namespace SimDM.ArtPipelineLab;

// Owns the editor bridge protocol, queue lifetime and batchmode fallback.
// Job state stays in PipelineJobService; this adapter only reports progress.
public sealed class UnityPipelineClient(PipelinePaths _paths, ProcessRunner _processRunner)
{
    public bool HasFreshHeartbeat()
    {
        if (!File.Exists(_paths.HeartbeatPath)) return false;
        return DateTime.UtcNow - File.GetLastWriteTimeUtc(_paths.HeartbeatPath) < TimeSpan.FromSeconds(8);
    }

    public bool HasLiveEditor()
    {
        if (!File.Exists(_paths.HeartbeatPath)) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_paths.HeartbeatPath));
            JsonElement root = document.RootElement;
            int processId = root.GetProperty("processId").GetInt32();
            string? projectRoot = root.GetProperty("projectRoot").GetString();
            if (!string.Equals(Path.GetFullPath(projectRoot ?? ""), Path.GetFullPath(_paths.RepositoryRoot),
                    StringComparison.Ordinal)) return false;
            using Process process = Process.GetProcessById(processId);
            return !process.HasExited && process.ProcessName.Contains("Unity", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or
                                      ArgumentException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task RunAsync(UnityJobRequest request, string unityRequestPath,
        Action<string> stage, Action<string> log, CancellationToken token)
    {
        string? queuedRequest = null;
        try
        {
            bool freshUnityHeartbeat = HasFreshHeartbeat();
            bool liveUnityEditor = freshUnityHeartbeat || HasLiveEditor();
            string unityStage = freshUnityHeartbeat
                ? "Unity Editor 正在处理"
                : liveUnityEditor
                    ? "Unity Editor 已打开但心跳暂停；等待解锁或恢复"
                    : "Unity batchmode 正在处理";
            stage(unityStage);
            if (liveUnityEditor)
            {
                queuedRequest = Path.Combine(_paths.QueueRoot, request.JobId + ".json");
                File.Copy(unityRequestPath, queuedRequest, overwrite: true);
                await WaitForUnityResult(request.ResultPath, request.StatusPath, stage, log, token);
            }
            else
            {
                int unityExit = await _processRunner.RunAsync(_paths.UnityExecutable,
                    new[] { "-batchmode", "-quit", "-projectPath", _paths.RepositoryRoot,
                        "-executeMethod", "SimDM.EditorTools.ArtPipeline.ArtPipelineBatch.RunFromCommandLine",
                        "-artPipelineJob", unityRequestPath, "-logFile", "-" },
                    _paths.RepositoryRoot, log, token);
                if (unityExit != 0 && File.Exists(request.ResultPath)) ValidateUnityResult(request.ResultPath);
                if (unityExit != 0) throw new InvalidOperationException($"Unity batchmode 失败，退出码 {unityExit}。");
            }
            ValidateUnityResult(request.ResultPath);
        }
        finally
        {
            if (queuedRequest != null && File.Exists(queuedRequest)) File.Delete(queuedRequest);
        }
    }

    private async Task WaitForUnityResult(string result, string status, Action<string> stage, Action<string> log, CancellationToken token)
    {
        DateTime deadline = DateTime.UtcNow.AddHours(3);
        string previous = "";
        while (!File.Exists(result))
        {
            token.ThrowIfCancellationRequested();
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待 Unity 结果超时。");
            if (File.Exists(status))
            {
                string current = File.ReadAllText(status);
                if (current != previous)
                {
                    previous = current;
                    try
                    {
                        using JsonDocument statusJson = JsonDocument.Parse(current);
                        if (statusJson.RootElement.TryGetProperty("stage", out JsonElement stageElement) &&
                            !string.IsNullOrWhiteSpace(stageElement.GetString()))
                        {
                            stage(stageElement.GetString()!);
                        }
                    }
                    catch (JsonException) { }
                    log("[Unity] " + current);
                }
            }
            await Task.Delay(500, token);
        }
    }

    private static void ValidateUnityResult(string resultPath)
    {
        if (!File.Exists(resultPath)) throw new FileNotFoundException("Unity 未生成结果文件。", resultPath);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(resultPath));
        if (json.RootElement.TryGetProperty("requiresDecision", out var review) && review.GetBoolean())
            throw new ExportOwnershipReviewException(resultPath);
        if (!json.RootElement.TryGetProperty("success", out JsonElement success) || !success.GetBoolean())
        {
            string error = json.RootElement.TryGetProperty("error", out JsonElement e) ? e.GetString() ?? "未知错误" : "未知错误";
            throw new InvalidOperationException("Unity 处理失败：" + error);
        }
    }

}

public sealed class ExportOwnershipReviewException(string resultPath) : Exception("Unity 导出归属需要确认")
{
    public string ResultPath { get; } = resultPath;
}
