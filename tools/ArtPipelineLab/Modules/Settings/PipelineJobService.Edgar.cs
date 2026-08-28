using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimDM.ArtPipelineLab;

public sealed class EdgarPlanRequest
{
    public string ProfileSha256 { get; set; } = "";
    public string GeneratorSettings { get; set; } = "Assets/Resources/Level/GeneratorSettings.asset";
}

public sealed partial class PipelineJobService
{
    // Explicit read-only preview. Never saves the Profile or starts a conversion.
    public async Task<JsonObject> PlanEdgarAsync(string id, EdgarPlanRequest request, CancellationToken token)
    {
        if (!await _singleJob.WaitAsync(0, token)) throw new InvalidOperationException("流水线正在处理，请稍后自动识别连接点。");
        try
        {
            if (_jobs.Values.Any(j => j.State is JobState.Queued or JobState.Auditing or JobState.ProcessingBlender or JobState.WaitingForUnity or JobState.ProcessingUnity))
                throw new InvalidOperationException("请等待当前转换完成后再识别连接点。");
            string profilePath = _paths.GetProfilePath(id);
            if (PipelinePaths.Sha256File(profilePath) != request.ProfileSha256)
                throw new InvalidOperationException("配置已变化，请重新载入后识别。");
            var profile = _paths.LoadProfile(id, _json);
            // Apply the same path whitelist used by the settings form.
            ProfileSettings.Patch(new JsonObject(), new JsonObject { ["edgar.generatorSettings"] = request.GeneratorSettings });
            var cell = ProfileSettings.CellSize(_paths, request.GeneratorSettings)
                ?? throw new InvalidOperationException("无法读取 Edgar 生成器的网格尺寸。");
            string source = _paths.ResolveRepositoryPath(profile.SourceBlend, true);
            string sourceHash = PipelinePaths.Sha256File(source);
            string directory = Path.Combine(_paths.RuntimeRoot, "ConnectorPlans");
            Directory.CreateDirectory(directory);
            string output = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            int code = await _blender.RunAsync(new[] {
                "-b", source, "--python-exit-code", "1", "--python", _paths.BlenderScript,
                "--", "edgar-connectors", "--profile", profilePath, "--output", output, "--cell-size",
                cell.X.ToString(CultureInfo.InvariantCulture), cell.Y.ToString(CultureInfo.InvariantCulture), cell.Z.ToString(CultureInfo.InvariantCulture),
            }, _ => { }, timeout.Token);
            if (code != 0 || !File.Exists(output))
                throw new InvalidOperationException("连接点读取未完成；源文件未修改。请重试或在审计中请求 AI 分析。");
            if (PipelinePaths.Sha256File(source) != sourceHash || PipelinePaths.Sha256File(profilePath) != request.ProfileSha256)
                throw new InvalidOperationException("识别期间源文件或配置发生变化，请重新识别。");
            var report = JsonNode.Parse(File.ReadAllText(output))!.AsObject();
            if (report["sourceSha256"]?.GetValue<string>() != sourceHash)
                throw new InvalidOperationException("识别结果与源文件指纹不一致。");
            report["profileSha256"] = request.ProfileSha256;
            // A later AI review can include unresolved connector evidence, only
            // while these source/profile fingerprints remain unchanged.
            report["generatorSettings"] = request.GeneratorSettings;
            WriteJsonAtomic(Path.Combine(directory, id + ".json"), report);
            return report;
        }
        finally { _singleJob.Release(); }
    }
}
