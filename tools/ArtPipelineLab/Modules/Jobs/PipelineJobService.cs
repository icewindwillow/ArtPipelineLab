using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimDM.ArtPipelineLab;

public sealed partial class PipelineJobService
{
    private readonly PipelinePaths _paths;
    private readonly BlenderPipelineClient _blender;
    private readonly UnityPipelineClient _unity;
    private readonly JsonSerializerOptions _json;
    private readonly ConcurrentDictionary<string, PipelineJob> _jobs = new();
    private readonly SemaphoreSlim _singleJob = new(1, 1);
    private readonly object _problemLogGate = new();

    public PipelineJobService(PipelinePaths paths, BlenderPipelineClient blender, UnityPipelineClient unity, JsonSerializerOptions json)
    {
        _paths = paths;
        _blender = blender;
        _unity = unity;
        _json = json;
        RestoreSavedJobs();
    }

    public IReadOnlyCollection<PipelineJob> Jobs => _jobs.Values.OrderByDescending(x => x.CreatedAt).ToArray();

    public PipelineJob Get(string id) => _jobs.TryGetValue(id, out var job)
        ? job
        : throw new KeyNotFoundException("任务不存在。");

    public PipelineJob StartAudit(string profileId, bool captureReferenceRender = false)
    {
        _paths.LoadProfile(profileId, _json);
        var job = new PipelineJob { ProfileId = profileId, CaptureReferenceRender = captureReferenceRender };
        _jobs[job.Id] = job;
        _ = Task.Run(() => AuditAsync(job));
        return job;
    }

    // The workbench restart control is intentionally a soft restart: cancel
    // in-memory work and discard its UI-visible history without touching any
    // source, profile, processed, or Unity output file.
    public void ResetWorkbenchSession()
    {
        foreach (PipelineJob job in _jobs.Values)
            job.Cancellation.Cancel();
        _jobs.Clear();
    }

    public void StartRun(string id)
    {
        PipelineJob job = Get(id);
        if (job.State != JobState.Approved) throw new InvalidOperationException("请先确认审计清单。");
        Transition(job, JobState.ProcessingBlender, "排队等待执行");
        _ = Task.Run(() => ExecuteAsync(job));
    }

    public void Cancel(string id)
    {
        PipelineJob job = Get(id);
        job.Cancellation.Cancel();
        if (job.State is JobState.Queued or JobState.AwaitingApproval or JobState.Approved)
            Transition(job, JobState.Cancelled, "已取消");
    }

    public bool HasFreshUnityHeartbeat() => _unity.HasFreshHeartbeat();
    public bool HasLiveUnityEditorProcess() => _unity.HasLiveEditor();

    public async Task RegisterAssetLibraryAsync(CancellationToken token)
    {
        await _singleJob.WaitAsync(token);
        try
        {
            string relative = Path.Combine("Blender", "AssetLibrary", "SimDM");
            string directory = _paths.ResolveRepositoryPath(relative);
            Directory.CreateDirectory(directory);
            bool registered = false;
            int exit = await _blender.RunAsync(
                new[] { "-b", "--python-exit-code", "1", "--python", _paths.BlenderScript, "--", "register-library", "--directory", relative },
                line =>
                {
                    Console.WriteLine(line);
                    if (line.StartsWith("ART_PIPELINE_LIBRARY_REGISTERED=", StringComparison.Ordinal)) registered = true;
                }, token);
            if (exit != 0 || !registered)
                throw new InvalidOperationException($"Blender Asset Library 注册失败，退出码 {exit}，且未收到成功标记。");
        }
        finally { _singleJob.Release(); }
    }

    private async Task AuditAsync(PipelineJob job)
    {
        bool acquired = false;
        try
        {
            await _singleJob.WaitAsync(job.Cancellation.Token);
            acquired = true;
            Transition(job, JobState.Auditing, "Blender 只读审计");
            ArtPipelineProfile profile = _paths.LoadProfile(job.ProfileId, _json);
            string profilePath = _paths.GetProfilePath(job.ProfileId);
            string sourcePath = _paths.ResolveRepositoryPath(profile.SourceBlend, true);
            job.SourceSha256 = PipelinePaths.Sha256File(sourcePath);
            job.ProfileSha256 = PipelinePaths.Sha256File(profilePath);
            string directory = JobDirectory(job);
            Directory.CreateDirectory(directory);
            string output = Path.Combine(directory, "audit.json");
            string thumbs = Path.Combine(directory, "thumbnails");
            var auditArguments = new List<string> { "-b", sourcePath, "--python-exit-code", "1", "--python", _paths.BlenderScript, "--", "audit", "--profile", profilePath, "--output", output, "--thumbnails", thumbs };
            if (!job.CaptureReferenceRender) auditArguments.Add("--skip-reference-render");
            int exit = await _blender.RunAsync( auditArguments,
                line => Log(job, line), job.Cancellation.Token);
            // A cancelled Blender child can report a non-zero exit instead of
            // throwing.  Preserve the user's cancel/restart intent.
            job.Cancellation.Token.ThrowIfCancellationRequested();
            if (exit != 0 || !File.Exists(output)) throw new InvalidOperationException($"Blender 审计失败，退出码 {exit}。");
            using JsonDocument audit = JsonDocument.Parse(File.ReadAllText(output));
            string reportedSource = audit.RootElement.GetProperty("sourceSha256").GetString() ?? "";
            if (!string.Equals(reportedSource, job.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Blender 审计期间源文件发生变化。");
            job.AuditPath = output;
            Transition(job, JobState.AwaitingApproval, "等待确认人工处理项");
        }
        catch (OperationCanceledException) { Transition(job, JobState.Cancelled, "已取消"); }
        catch (Exception error) { Fail(job, error); }
        finally { if (acquired) _singleJob.Release(); }
    }

    private async Task ExecuteAsync(PipelineJob job)
    {
        bool acquired = false;
        try
        {
            await _singleJob.WaitAsync(job.Cancellation.Token);
            acquired = true;
            ArtPipelineProfile profile = _paths.LoadProfile(job.ProfileId, _json);
            string profilePath = _paths.GetProfilePath(job.ProfileId);
            string sourcePath = _paths.ResolveRepositoryPath(profile.SourceBlend, true);
            if (PipelinePaths.Sha256File(sourcePath) != job.SourceSha256 || PipelinePaths.Sha256File(profilePath) != job.ProfileSha256)
                throw new InvalidOperationException("源文件或 Profile 已在确认后变化，请重新审计。");
            if (string.IsNullOrWhiteSpace(job.DecisionPath)) throw new InvalidOperationException("确认清单不存在。");

            Transition(job, JobState.ProcessingBlender, "生成派生 Blender、资产库与 FBX");
            string handoff = Path.Combine(JobDirectory(job), "unity-handoff.json");
            string ownershipReport = Path.Combine(JobDirectory(job), "export-ownership-conflicts.json");
            if (File.Exists(ownershipReport)) File.Delete(ownershipReport);
            int blenderExit = await _blender.RunAsync(
                new[] { "-b", sourcePath, "--python-exit-code", "1", "--python", _paths.BlenderScript, "--", "execute", "--profile", profilePath,
                    "--decision", job.DecisionPath, "--audit", job.AuditPath!, "--handoff", handoff },
                line => Log(job, line), job.Cancellation.Token);
            // Process termination on a workbench restart may surface as a
            // non-zero Blender exit.  It is cancellation, not a conversion
            // failure, and must take the cancellation path below.
            job.Cancellation.Token.ThrowIfCancellationRequested();
            if (blenderExit != 0 && File.Exists(ownershipReport))
            {
                RequestExportOwnershipReview(job, JsonNode.Parse(File.ReadAllText(ownershipReport))!,
                    "导出归属出现新的不确定项，请在需求面板确认；尚未进入 Unity。");
                return;
            }
            if (blenderExit != 0 || !File.Exists(handoff)) throw new InvalidOperationException($"Blender 执行失败，退出码 {blenderExit}。");
            job.HandoffPath = handoff;

            if (job.WriteBackSource)
            {
                Transition(job, JobState.ProcessingBlender, "备份并清理源 Blender");
                SourceWritebackPaths writeback = _paths.GetSourceWritebackPaths(profile, job.Id, DateTimeOffset.Now);
                string backupPath = _paths.ResolveRepositoryPath(writeback.BackupRelativePath);
                string reportPath = _paths.ResolveRepositoryPath(writeback.ReportRelativePath);
                job.SourceBackupPath = writeback.BackupRelativePath;
                job.SourceWritebackReportPath = writeback.ReportRelativePath;
                int writebackExit = await _blender.RunAsync(
                    new[] { "-b", sourcePath, "--python-exit-code", "1", "--python", _paths.BlenderScript, "--", "write-source",
                        "--profile", profilePath, "--decision", job.DecisionPath, "--audit", job.AuditPath!,
                        "--backup", writeback.BackupRelativePath, "--report", writeback.ReportRelativePath },
                    line => Log(job, line), job.Cancellation.Token);
                job.Cancellation.Token.ThrowIfCancellationRequested();
                if (writebackExit != 0 || !File.Exists(backupPath) || !File.Exists(reportPath))
                    throw new InvalidOperationException($"源 Blender 写回失败，退出码 {writebackExit}；已生成的备份会保留供恢复。");
                using JsonDocument writebackReport = JsonDocument.Parse(File.ReadAllText(reportPath));
                JsonElement reportRoot = writebackReport.RootElement;
                string before = reportRoot.GetProperty("sourceSha256Before").GetString() ?? "";
                string backupSha = reportRoot.GetProperty("backupSha256").GetString() ?? "";
                string after = reportRoot.GetProperty("sourceSha256After").GetString() ?? "";
                if (!string.Equals(before, job.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(backupSha, job.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(after) ||
                    !string.Equals(PipelinePaths.Sha256File(backupPath), job.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(PipelinePaths.Sha256File(sourcePath), after, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("源 Blender 写回后的备份或校验和验证失败；请使用保留的备份恢复。 ");
                job.SourceSha256AfterWriteback = after;
                Log(job, $"源文件已清理；备份：{writeback.BackupRelativePath}");
            }

            Transition(job, JobState.WaitingForUnity, "等待 Unity 执行");
            string unityRequestPath = Path.Combine(JobDirectory(job), "unity-job.json");
            string unityResultPath = Path.Combine(JobDirectory(job), "unity-result.json");
            string unityStatusPath = Path.Combine(JobDirectory(job), "unity-status.json");
            var unityRequest = new UnityJobRequest
            {
                JobId = job.Id,
                ProjectRoot = _paths.RepositoryRoot,
                ProfilePath = profilePath,
                HandoffPath = handoff,
                ResultPath = unityResultPath,
                StatusPath = unityStatusPath,
            };
            WriteJsonAtomic(unityRequestPath, unityRequest);
            job.UnityResultPath = unityResultPath;

            await _unity.RunAsync(unityRequest, unityRequestPath,
                stage => Transition(job, JobState.ProcessingUnity, stage),
                line => Log(job, line), job.Cancellation.Token);
            Transition(job, JobState.Completed, "全部完成");
        }
        catch (ExportOwnershipReviewException error)
        {
            var result = JsonNode.Parse(File.ReadAllText(error.ResultPath))!;
            RequestExportOwnershipReview(job,
                new JsonObject { ["conflicts"] = result["exportOwnershipConflicts"]?.DeepClone() },
                "导出归属需要确认；Unity 资产未修改。");
        }
        catch (OperationCanceledException) { Transition(job, JobState.Cancelled, "已取消"); }
        catch (Exception error) { Fail(job, error); }
        finally
        {
            if (acquired) _singleJob.Release();
        }
    }

    internal void RequestExportOwnershipReview(PipelineJob job, JsonNode ownership, string stage)
    {
        var report = JsonNode.Parse(File.ReadAllText(job.AuditPath!))!.AsObject();
        report["exportOwnership"] = ownership.DeepClone();
        string reviewPath = Path.Combine(JobDirectory(job), $"audit-ownership-review-{Guid.NewGuid():N}.json");
        WriteJsonAtomic(reviewPath, report);
        job.AuditPath = reviewPath;
        job.DecisionPath = null;
        job.HandoffPath = null;
        job.UnityResultPath = null;
        job.Error = null;
        Transition(job, JobState.AwaitingApproval, stage);
    }

    private string JobDirectory(PipelineJob job) => Path.Combine(_paths.JobsRoot, job.Id);

    private void Log(PipelineJob job, string line)
    {
        const string unityStagePrefix = "[ArtPipeline] ";
        int unityStageIndex = line.IndexOf(unityStagePrefix, StringComparison.Ordinal);
        if (unityStageIndex >= 0)
            job.Stage = line[(unityStageIndex + unityStagePrefix.Length)..].Trim();
        lock (job.Logs)
        {
            job.Logs.Add($"{DateTimeOffset.Now:HH:mm:ss} {line}");
            if (job.Logs.Count > 2000) job.Logs.RemoveRange(0, job.Logs.Count - 2000);
        }
        job.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private void Transition(PipelineJob job, JobState state, string stage)
    {
        job.State = state;
        job.Stage = stage;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        Log(job, stage);
        PersistJob(job);
    }

    private void Fail(PipelineJob job, Exception error)
    {
        job.Error = error.Message;
        Transition(job, JobState.Failed, "失败");
        Log(job, error.ToString());
        PersistJob(job);
        RecordProblem("pipeline-job", job, error);
    }

    internal void RecordProblem(string kind, PipelineJob? job, Exception error)
    {
        string[] logTail = Array.Empty<string>();
        if (job != null)
        {
            lock (job.Logs) logTail = job.Logs.TakeLast(80).ToArray();
        }
        string details = error.ToString();
        string fingerprint = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(error.GetType().FullName + "\n" + error.Message))).ToLowerInvariant();
        var record = new
        {
            utc = DateTimeOffset.UtcNow,
            kind,
            fingerprint,
            jobId = job?.Id,
            profileId = job?.ProfileId,
            state = job?.State.ToString(),
            stage = job?.Stage,
            errorType = error.GetType().FullName,
            message = error.Message,
            details,
            logTail,
        };
        try
        {
            lock (_problemLogGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_paths.ProblemLogPath)!);
                File.AppendAllText(_paths.ProblemLogPath,
                    JsonSerializer.Serialize(record, _json) + Environment.NewLine, new UTF8Encoding(false));
            }
        }
        catch (IOException writeError)
        {
            Console.Error.WriteLine("Cannot append workbench problem log: " + writeError.Message);
        }
    }

    private void WriteJsonAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, _json), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }
}
