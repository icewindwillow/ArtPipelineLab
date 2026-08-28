using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimDM.ArtPipelineLab;

// The model can select existing, server-issued candidates only. It cannot return
// executable code, paths to write, new material parameters, or blanket approval.
public sealed class AiRepairService(PipelinePaths paths, PipelineJobService jobs,
    IHostApplicationLifetime lifetime, IAiRepairClient client)
{
    private readonly ConcurrentDictionary<string, (AiRepairContext Context, AiRepairReview Review)> _reviews = new();
    private readonly SemaphoreSlim _singleReview = new(1, 1);
    private readonly object _gate = new();
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public AiRepairContext GetContext(string jobId)
    {
        PipelineJob job = jobs.Get(jobId);
        if (job.State != JobState.AwaitingApproval || string.IsNullOrWhiteSpace(job.AuditPath))
            throw new InvalidOperationException("请等待审计完成后再进行 AI 处理。");
        string profilePath = paths.GetProfilePath(job.ProfileId);
        var profile = JsonNode.Parse(File.ReadAllText(profilePath))!.AsObject();
        if (PipelinePaths.Sha256File(profilePath) != job.ProfileSha256 ||
            PipelinePaths.Sha256File(paths.ResolveRepositoryPath(profile["sourceBlend"]!.GetValue<string>(), true)) != job.SourceSha256)
            throw new InvalidOperationException("源文件或 Profile 已改变，请重新审计后再请求 AI。");
        var audit = JsonNode.Parse(File.ReadAllText(job.AuditPath))!.AsObject();
        var candidates = BuildCandidates(profile, audit, Directory.EnumerateFiles(paths.ProfilesRoot, "*.json")
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => (Path.GetFileNameWithoutExtension(p), JsonNode.Parse(File.ReadAllText(p))!.AsObject())));
        var payload = new JsonObject {
            ["profileId"] = job.ProfileId,
            ["fatalIssues"] = audit["fatalIssues"]?.DeepClone() ?? new JsonArray(),
            ["materialWarnings"] = audit["materialWarnings"]?.DeepClone() ?? new JsonArray(),
            ["exportOwnership"] = audit["exportOwnership"]?.DeepClone(),
            ["structuralWarnings"] = audit["structuralWarnings"]?.DeepClone() ?? new JsonArray(),
            ["reusableMetadataCleanupCandidates"] = audit["reusableMetadataCleanupCandidates"]?.DeepClone() ?? new JsonArray(),
            ["materialClasses"] = profile["materialClasses"]?.DeepClone() ?? new JsonObject(),
            ["candidates"] = JsonSerializer.SerializeToNode(candidates, Json),
        };
        string connectorPath = Path.Combine(paths.RuntimeRoot, "ConnectorPlans", job.ProfileId + ".json");
        if (File.Exists(connectorPath))
        {
            var connector = JsonNode.Parse(File.ReadAllText(connectorPath))!;
            if (connector["sourceSha256"]?.GetValue<string>() == job.SourceSha256 &&
                connector["profileSha256"]?.GetValue<string>() == job.ProfileSha256)
                payload["edgarConnectors"] = connector.DeepClone();
        }
        string encoded = payload.ToJsonString();
        if (encoded.Length > 60000) throw new InvalidOperationException("审计摘要过大，请先缩小问题范围。");
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            job.SourceSha256 + job.ProfileSha256 + encoded))).ToLowerInvariant();
        return new(jobId, job.ProfileId, job.SourceSha256, job.ProfileSha256, hash, payload, candidates);
    }

    internal static List<AiMaterialCandidate> BuildCandidates(JsonObject profile, JsonObject audit,
        IEnumerable<(string Id, JsonObject Profile)> references)
    {
        var configured = profile["materialClasses"] as JsonObject ?? new JsonObject();
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in audit["materialClassifications"]?.AsArray() ?? new JsonArray())
        {
            void Add(JsonNode? node) { string value = node?.GetValue<string>() ?? "";
                if (value.Length > 0 && value != "Unclassified" && !configured.ContainsKey(value)) missing.Add(value); }
            Add(record?["materialClass"]); Add(record?["blenderMaterialClass"]); Add(record?["profileOverride"]);
            foreach (var item in record?["objectDeclarations"]?.AsArray() ?? new JsonArray()) Add(item?["surfaceClass"]);
        }
        var result = new List<AiMaterialCandidate>();
        foreach (var reference in references)
            foreach (string name in missing.OrderBy(x => x, StringComparer.Ordinal))
                if (reference.Profile["materialClasses"]?[name] is JsonObject settings)
                    result.Add(new($"{reference.Id}:{name}", name, reference.Id, (JsonObject)settings.DeepClone()));
        return result;
    }

    public AiRepairReview Start(string jobId, AiRepairRequest request)
    {
        if (!request.ConsentToSend) throw new InvalidOperationException("需要先确认将审计摘要发送到 ChatGPT/Codex。");
        var context = GetContext(jobId);
        if (context.ContextHash != request.ContextHash) throw new InvalidOperationException("预览内容已变化，请重新打开 AI 处理。");
        if (CodexRepairClient.FindCodex() is null) throw new InvalidOperationException("未找到 Codex CLI。请安装并使用 ChatGPT 登录，或设置 ART_PIPELINE_CODEX。");
        lock (_gate)
        {
            var existing = _reviews.Values.FirstOrDefault(v => v.Context.JobId == jobId &&
                v.Context.ContextHash == context.ContextHash && v.Review.State == "Analyzing");
            if (existing.Review is not null) return existing.Review;
            if (_reviews.Count >= 100) throw new InvalidOperationException("本次服务的 AI 请求已达上限，请重启服务后继续。");
            if (!_singleReview.Wait(0)) throw new InvalidOperationException("已有 AI 分析正在执行，请稍后重试。");
            string id = Guid.NewGuid().ToString("N");
            var review = new AiRepairReview(id, jobId, "Analyzing", "ChatGPT/Codex 正在分析…", [], []);
            _reviews[id] = (context, review);
            _ = Task.Run(() => AnalyzeAsync(id, context));
            return review;
        }
    }

    public AiRepairReview Get(string id) => _reviews.TryGetValue(id, out var value)
        ? value.Review : throw new KeyNotFoundException("AI 请求不存在，服务重启后请重新分析。");

    internal static IReadOnlyList<AiMaterialCandidate> ValidateAnswer(AiRepairAnswer answer, AiRepairContext context)
    {
        if (string.IsNullOrWhiteSpace(answer.Summary) || answer.Summary.Length > 12000 ||
            answer.CandidateIds is null || answer.ManualSteps is null || answer.ManualSteps.Length > 30 ||
            answer.ManualSteps.Any(s => s is null || s.Length > 4000))
            throw new InvalidOperationException("AI 返回格式不合法，未应用任何修改。");
        var fixes = new List<AiMaterialCandidate>();
        foreach (string id in answer.CandidateIds.Distinct(StringComparer.Ordinal))
        {
            var candidate = context.Candidates.SingleOrDefault(c => c.Id == id)
                ?? throw new InvalidOperationException("AI 建议了清单外的修改，已拒绝。");
            if (fixes.Any(c => c.ClassName == candidate.ClassName))
                throw new InvalidOperationException("AI 为同一材质分类选择了多个规则，已拒绝。");
            fixes.Add(candidate);
        }
        return fixes;
    }

    private async Task AnalyzeAsync(string id, AiRepairContext context)
    {
        try
        {
            string output = await client.AnalyzeAsync(context.Payload.ToJsonString(), lifetime.ApplicationStopping);
            var answer = JsonSerializer.Deserialize<AiRepairAnswer>(output, Json)
                ?? throw new InvalidOperationException("AI 返回了空结果。");
            var fixes = ValidateAnswer(answer, context);
            _reviews[id] = (context, new(id, context.JobId, "Ready", answer.Summary, fixes, answer.ManualSteps));
        }
        catch (Exception error)
        {
            // Do not expose raw CLI stderr, environment variables, or credentials.
            _reviews[id] = (context, new(id, context.JobId, "Failed", "AI 分析失败，未修改文件。", [], [],
                error is OperationCanceledException ? "分析超时或服务已停止，请重试。" : error.Message));
        }
        finally { _singleReview.Release(); }
    }

    public PipelineJob Apply(string id, AiApplyRequest request)
    {
        if (!request.Confirmed) throw new InvalidOperationException("请先确认 AI 修复预览。");
        lock (_gate)
        {
            if (!_reviews.TryGetValue(id, out var value)) throw new KeyNotFoundException("AI 请求不存在。");
            if (value.Review.State == "Applied") return jobs.Get(value.Review.ReplacementJobId!);
            if (value.Review.State != "Ready" || value.Review.Fixes.Count == 0)
                throw new InvalidOperationException("当前没有可应用的 AI 修复。");
            if (GetContext(value.Context.JobId).ContextHash != value.Context.ContextHash)
                throw new InvalidOperationException("源资产、Profile 或参考规则已变化，请重新审计并分析。");
            var replacement = jobs.ApplyAiMaterialClasses(value.Context, value.Review.Fixes, id);
            _reviews[id] = (value.Context, value.Review with { State = "Applied", ReplacementJobId = replacement.Id });
            return replacement;
        }
    }
}
