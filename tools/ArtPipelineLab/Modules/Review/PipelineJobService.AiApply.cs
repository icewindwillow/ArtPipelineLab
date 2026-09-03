using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimDM.ArtPipelineLab;

public sealed partial class PipelineJobService
{
    internal PipelineJob ApplyAiMaterialClasses(AiRepairContext context, IReadOnlyList<AiMaterialCandidate> fixes, string reviewId)
    {
        if (!_singleJob.Wait(0)) throw new InvalidOperationException("流水线忙碌，请稍后应用 AI 修复。");
        PipelineJob job;
        try
        {
            job = Get(context.JobId);
            string path = _paths.GetProfilePath(job.ProfileId);
            var profile = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            if (job.State != JobState.AwaitingApproval || PipelinePaths.Sha256File(path) != context.ProfileSha256 ||
                PipelinePaths.Sha256File(_paths.ResolveRepositoryPath(profile["sourceBlend"]!.GetValue<string>(), true)) != context.SourceSha256)
                throw new InvalidOperationException("任务或文件已改变，不能应用旧方案。");
            profile = BuildAiPatchedProfile(profile, fixes);
            _paths.ValidateProfile(profile.Deserialize<ArtPipelineProfile>(_json)!);
            string backup = Path.Combine(JobDirectory(job), $"ai-profile-before-{reviewId}.json");
            File.Copy(path, backup, overwrite: false);
            WriteJsonAtomic(path, profile);
            Transition(job, JobState.Cancelled, $"已确认应用 AI 材质规则；旧审计失效，Profile 备份：{Path.GetFileName(backup)}");
        }
        finally { _singleJob.Release(); }
        return StartAudit(job.ProfileId, job.CaptureReferenceRender);
    }

    internal static JsonObject BuildAiPatchedProfile(JsonObject original, IReadOnlyList<AiMaterialCandidate> fixes)
    {
        var profile = (JsonObject)original.DeepClone();
        var classes = profile["materialClasses"] as JsonObject ?? new JsonObject();
        if (profile["materialClasses"] is null) profile["materialClasses"] = classes;
        foreach (var fix in fixes)
        {
            if (classes.ContainsKey(fix.ClassName)) throw new InvalidOperationException("AI 不允许覆盖已有分类。");
            classes.Add(fix.ClassName, fix.Settings.DeepClone());
        }
        return profile;
    }

    internal PipelineJob ApplyAiProfileReview(AiRepairContext context,
        IReadOnlyList<AiMaterialCandidate> materialFixes,
        IReadOnlyList<AiProfileAssetCandidate> profileFixes, string reviewId)
    {
        if (!_singleJob.Wait(0)) throw new InvalidOperationException("流水线忙碌，请稍后应用 AI 修复。");
        try
        {
        PipelineJob job = Get(context.JobId);
        string path = _paths.GetProfilePath(job.ProfileId);
        var profile = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        if (job.State != JobState.AwaitingApproval || PipelinePaths.Sha256File(path) != context.ProfileSha256)
            throw new InvalidOperationException("任务或 Profile 已改变，不能应用旧方案。");
        var assets = profile["assets"] as JsonArray ?? new JsonArray();
        var ids = assets.OfType<JsonObject>().Select(x => x["assetId"]?.GetValue<string>())
            .Where(x => x is not null).ToHashSet(StringComparer.Ordinal);
        foreach (var fix in profileFixes)
        {
            string assetId = fix.Asset["assetId"]?.GetValue<string>() ?? "";
            if (assetId.Length == 0 || !ids.Add(assetId))
                throw new InvalidOperationException("AI 返回了重复或无效的 Profile 资产。");
            assets.Add(fix.Asset.DeepClone());
        }
        profile["assets"] = assets;
        profile = BuildAiPatchedProfile(profile, materialFixes);
        _paths.ValidateProfile(profile.Deserialize<ArtPipelineProfile>(_json)!);
        string backup = Path.Combine(JobDirectory(job), $"ai-profile-before-{reviewId}.json");
        File.Copy(path, backup, overwrite: false);
        WriteJsonAtomic(path, profile);
        Transition(job, JobState.Cancelled, $"已确认应用 AI Profile 校验结果；旧审计失效，Profile 备份：{Path.GetFileName(backup)}");
        return StartAudit(job.ProfileId, job.CaptureReferenceRender);
        }
        finally { _singleJob.Release(); }
    }
}
