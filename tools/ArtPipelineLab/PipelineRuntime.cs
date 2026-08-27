using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimDM.ArtPipelineLab;

public sealed class PipelinePaths
{
    public string RepositoryRoot { get; }
    public string ProfilesRoot => Path.Combine(RepositoryRoot, "Blender", "Pipeline", "Profiles");
    public string RuntimeRoot => Path.Combine(RepositoryRoot, "Library", "ArtPipeline");
    public string JobsRoot => Path.Combine(RuntimeRoot, "Jobs");
    public string QueueRoot => Path.Combine(RuntimeRoot, "Queue");
    public string HeartbeatPath => Path.Combine(RuntimeRoot, "heartbeat.json");
    public string BlenderScript => Path.Combine(RepositoryRoot, "Blender", "Pipeline", "art_pipeline.py");
    public string MeshStandardizationScript => Path.Combine(
        RepositoryRoot, "Blender", "Pipeline", "standardize_shared_mesh_group.py");
    public string BlenderExecutable { get; }
    public string UnityExecutable { get; }

    public PipelinePaths()
    {
        RepositoryRoot = FindRepositoryRoot();
        BlenderExecutable = Environment.GetEnvironmentVariable("SIMDM_BLENDER")
            ?? "/Applications/Blender.app/Contents/MacOS/Blender";
        string version = ReadUnityVersion();
        string hubUnity = $"/Applications/Unity/Hub/Editor/{version}/Unity.app/Contents/MacOS/Unity";
        string directUnity = $"/Applications/Unity/Unity-{version}/Unity.app/Contents/MacOS/Unity";
        UnityExecutable = Environment.GetEnvironmentVariable("SIMDM_UNITY")
            ?? (File.Exists(hubUnity) ? hubUnity : directUnity);
        Directory.CreateDirectory(JobsRoot);
        Directory.CreateDirectory(QueueRoot);
    }

    public string ResolveRepositoryPath(string relativePath, bool mustExist = false)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) throw new InvalidOperationException("路径不能为空。");
        if (Path.IsPathRooted(relativePath)) throw new InvalidOperationException("Profile 只能使用仓库相对路径。");
        string full = Path.GetFullPath(Path.Combine(RepositoryRoot, relativePath));
        string root = Path.GetFullPath(RepositoryRoot) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.Ordinal))
            throw new InvalidOperationException($"路径越过仓库边界：{relativePath}");
        if (mustExist && !File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException("Profile 引用的路径不存在。", full);
        return full;
    }

    public string GetProfilePath(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId) || profileId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            profileId.Contains('/') || profileId.Contains('\\'))
            throw new InvalidOperationException("非法 Profile ID。");
        return ResolveRepositoryPath(Path.Combine("Blender", "Pipeline", "Profiles", profileId + ".json"), true);
    }

    public ArtPipelineProfile LoadProfile(string profileId, JsonSerializerOptions json)
    {
        string path = GetProfilePath(profileId);
        var profile = JsonSerializer.Deserialize<ArtPipelineProfile>(File.ReadAllText(path), json)
            ?? throw new InvalidOperationException("无法读取 Profile。");
        ValidateProfile(profile);
        return profile;
    }

    public void ValidateProfile(ArtPipelineProfile profile)
    {
        if (profile.SchemaVersion != PipelineSchema.CurrentVersion)
            throw new InvalidOperationException($"不支持的 Profile schemaVersion：{profile.SchemaVersion}");
        if (string.IsNullOrWhiteSpace(profile.PackId)) throw new InvalidOperationException("Profile 缺少 packId。");
        ResolveRepositoryPath(profile.SourceBlend, true);
        ResolveRepositoryPath(profile.ProcessedBlend);
        ResolveRepositoryPath(profile.AssetLibraryBlend);
        foreach (string output in new[]
                 {
                     profile.Unity.ModelRoot, profile.Unity.TextureRoot, profile.Unity.MaterialRoot,
                     profile.Unity.PrefabRoot, profile.Unity.ArtShellPrefab, profile.Unity.ValidationScene,
                     profile.Unity.EdgarPrefab, profile.Render.OutputPng
                 }.Where(x => !string.IsNullOrWhiteSpace(x)))
            ResolveRepositoryPath(output);
        if (profile.Assets.GroupBy(x => x.AssetId, StringComparer.Ordinal).Any(x => x.Count() > 1))
            throw new InvalidOperationException("Profile 中 assetId 必须唯一。");
        PortableLightingProfile portable = profile.Render.PortableLighting;
        DecalBatchingProfile decalBatching = profile.Render.DecalBatching;
        if (decalBatching.MinimumInstanceCount < 2 || decalBatching.MinimumInstanceCount > 512)
            throw new InvalidOperationException("decalBatching.minimumInstanceCount 必须为 2–512。 ");
        if (decalBatching.ExcludeMaterialClasses.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("decalBatching.excludeMaterialClasses 不能包含空分类。 ");
        if (portable.Enabled)
        {
            if (!string.Equals(portable.Mode, "PrivateLightmap", StringComparison.Ordinal))
                throw new InvalidOperationException("portableLighting.mode 首版仅支持 PrivateLightmap。");
            if (!new[] { "RotateWithRoom", "BakeFourVariants", "DisallowRotation" }
                    .Contains(portable.RotationPolicy, StringComparer.Ordinal))
                throw new InvalidOperationException("portableLighting.rotationPolicy 无效。");
            if (!string.Equals(portable.TransparentPolicy, "Realtime", StringComparison.Ordinal) ||
                !string.Equals(portable.DynamicObjectPolicy, "LightProbes", StringComparison.Ordinal))
                throw new InvalidOperationException("首版便携光照仅支持 Realtime 透明材质和 LightProbes 动态物体。");
            if (portable.BakeEdgarConnectors && !profile.Edgar.Enabled)
                throw new InvalidOperationException("portableLighting.bakeEdgarConnectors 需要启用 Edgar。");
            if (portable.DoubleSidedConnectorBake && !portable.BakeEdgarConnectors)
                throw new InvalidOperationException(
                    "portableLighting.doubleSidedConnectorBake 需要同时启用 bakeEdgarConnectors。");
            if (!profile.Assets.Any(asset => asset.IncludeInRoom))
                throw new InvalidOperationException(
                    "portableLighting 已启用，但 Profile 没有显式 includeInRoom 资产；无法确定房间 ArtShell 的烘焙边界。");
        }
        foreach (var asset in profile.Assets)
        {
            if (string.IsNullOrWhiteSpace(asset.AssetId)) throw new InvalidOperationException("资产缺少 assetId。");
            if (string.IsNullOrWhiteSpace(asset.SourceObject) == string.IsNullOrWhiteSpace(asset.SourceCollection))
                throw new InvalidOperationException($"资产 {asset.AssetId} 必须且只能设置 sourceObject/sourceCollection 之一。");
            if (asset.ExpectedMeshCount is <= 0)
                throw new InvalidOperationException($"资产 {asset.AssetId} 的 expectedMeshCount 必须大于 0。");
            if (asset.RequiredExportObjects.Intersect(asset.ExcludeObjects, StringComparer.Ordinal).Any())
                throw new InvalidOperationException($"资产 {asset.AssetId} 的必需导出对象不能同时位于 excludeObjects。");
            if (asset.RequiredNameCounts.Any(contract => string.IsNullOrWhiteSpace(contract.Prefix) || contract.Minimum < 1))
                throw new InvalidOperationException($"资产 {asset.AssetId} 的 requiredNameCounts 必须包含非空 prefix 和正数 minimum。");
        }
        if (profile.RasterizeGroups.GroupBy(x => x.Id, StringComparer.Ordinal).Any(x => x.Count() > 1))
            throw new InvalidOperationException("Profile 中 rasterizeGroups.id 必须唯一。");
        foreach (var group in profile.RasterizeGroups)
        {
            if (string.IsNullOrWhiteSpace(group.Id) || string.IsNullOrWhiteSpace(group.RootObject) ||
                string.IsNullOrWhiteSpace(group.BackgroundObject) || string.IsNullOrWhiteSpace(group.OutputObject) ||
                string.IsNullOrWhiteSpace(group.OutputMaterial) || string.IsNullOrWhiteSpace(group.TexturePath) ||
                group.ContentObjects.Count == 0)
                throw new InvalidOperationException("rasterizeGroups 必须声明 id、根对象、背景、内容、输出对象、材质和贴图路径。");
            if (!new[] { "-X", "+X", "-Y", "+Y", "-Z", "+Z" }.Contains(group.ProjectionAxis))
                throw new InvalidOperationException($"贴图化组 {group.Id} 的 projectionAxis 无效。");
            if (group.Width < 64 || group.Height is < 64)
                throw new InvalidOperationException($"贴图化组 {group.Id} 的输出分辨率过低。");
            foreach (var adjustment in group.ColorAdjustments)
            {
                if (adjustment.Region.Count != 4 || adjustment.Region.Any(value => value < 0f || value > 1f) ||
                    adjustment.Region[0] >= adjustment.Region[2] || adjustment.Region[1] >= adjustment.Region[3] ||
                    adjustment.HueMin < 0f || adjustment.HueMax > 1f || adjustment.HueMin > adjustment.HueMax ||
                    adjustment.SaturationMin < 0f || adjustment.SaturationMax > 1f || adjustment.SaturationMin > adjustment.SaturationMax ||
                    adjustment.ValueMin < 0f || adjustment.ValueMax > 1f || adjustment.ValueMin > adjustment.ValueMax ||
                    adjustment.TargetValueMax < 0f || adjustment.TargetValueMax > 1f)
                    throw new InvalidOperationException($"贴图化组 {group.Id} 的 colorAdjustments 参数无效。");
            }
            ResolveRepositoryPath(group.TexturePath);
        }
        foreach ((string name, MaterialClassProfile materialClass) in profile.MaterialClasses)
        {
            if (string.IsNullOrWhiteSpace(name) || materialClass.AlbedoMultiplier < 0f || materialClass.AlbedoMultiplier > 4f ||
                materialClass.Metallic is < 0f or > 1f || materialClass.Smoothness is < 0f or > 1f ||
                materialClass.EmissionIntensity is < 0f)
                throw new InvalidOperationException($"材质分类 {name} 的参数无效。");
        }
        if (profile.MaterialOverrides.GroupBy(item => item.SourceMaterial, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new InvalidOperationException("materialOverrides.sourceMaterial 必须唯一。");
        foreach (MaterialOverrideProfile materialOverride in profile.MaterialOverrides)
        {
            if (string.IsNullOrWhiteSpace(materialOverride.SourceMaterial))
                throw new InvalidOperationException("materialOverrides 缺少 sourceMaterial。");
            if (!string.IsNullOrWhiteSpace(materialOverride.MaterialClass) &&
                !profile.MaterialClasses.ContainsKey(materialOverride.MaterialClass))
                throw new InvalidOperationException(
                    $"材质 {materialOverride.SourceMaterial} 引用了未定义的分类 {materialOverride.MaterialClass}。");
        }
    }

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public SourceWritebackPaths GetSourceWritebackPaths(
        ArtPipelineProfile profile, string jobId, DateTimeOffset timestamp)
    {
        if (string.IsNullOrWhiteSpace(jobId) || jobId.Any(character => !char.IsAsciiLetterOrDigit(character)))
            throw new InvalidOperationException("非法任务 ID。");
        string sourcePath = ResolveRepositoryPath(profile.SourceBlend, true);
        string stem = Path.GetFileNameWithoutExtension(sourcePath);
        string suffix = timestamp.ToLocalTime().ToString("yyyyMMdd_HHmmss") + "_" + jobId[..Math.Min(8, jobId.Length)];
        string backup = Path.Combine("Blender", "Backups", "ArtPipeline",
            $"{stem}_before_source_writeback_{suffix}.blend");
        string report = Path.Combine("Library", "ArtPipeline", "Jobs", jobId, "source-writeback.json");
        ResolveRepositoryPath(backup);
        ResolveRepositoryPath(report);
        return new SourceWritebackPaths(
            backup.Replace('\\', '/'), report.Replace('\\', '/'));
    }

    public MeshStandardizationPaths GetMeshStandardizationPaths(
        ArtPipelineProfile profile, string jobId, DateTimeOffset timestamp)
    {
        if (string.IsNullOrWhiteSpace(jobId) || jobId.Any(character => !char.IsAsciiLetterOrDigit(character)))
            throw new InvalidOperationException("非法任务 ID。");
        string sourcePath = ResolveRepositoryPath(profile.SourceBlend, true);
        string stem = Path.GetFileNameWithoutExtension(sourcePath);
        string suffix = timestamp.ToLocalTime().ToString("yyyyMMdd_HHmmss") + "_" + jobId[..Math.Min(8, jobId.Length)];
        string backup = Path.Combine("Blender", "Backups", "ArtPipeline",
            $"{stem}_before_mesh_standardization_{suffix}.blend");
        string report = Path.Combine("Library", "ArtPipeline", "Jobs", jobId, "mesh-standardization.json");
        string objectList = Path.Combine("Library", "ArtPipeline", "Jobs", jobId, "mesh-standardization-objects.json");
        ResolveRepositoryPath(backup);
        ResolveRepositoryPath(report);
        ResolveRepositoryPath(objectList);
        return new MeshStandardizationPaths(
            backup.Replace('\\', '/'), report.Replace('\\', '/'), objectList.Replace('\\', '/'));
    }

    private string ReadUnityVersion()
    {
        string path = Path.Combine(RepositoryRoot, "ProjectSettings", "ProjectVersion.txt");
        string line = File.ReadLines(path).First(x => x.StartsWith("m_EditorVersion:"));
        return line[(line.IndexOf(':') + 1)..].Trim();
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current != null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "Assets")) &&
                Directory.Exists(Path.Combine(current.FullName, "Blender"))) return current.FullName;
            current = current.Parent;
        }
        current = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (current != null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "Assets")) &&
                Directory.Exists(Path.Combine(current.FullName, "Blender"))) return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("找不到 SimDM 仓库根目录。");
    }
}

public sealed class ProcessRunner
{
    public async Task<int> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        Action<string> onLine,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException("外部工具不存在。", executable);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.Start();
        Task stdout = PumpAsync(process.StandardOutput, onLine, cancellationToken);
        Task stderr = PumpAsync(process.StandardError, onLine, cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        return process.ExitCode;
    }

    private static async Task PumpAsync(StreamReader reader, Action<string> onLine, CancellationToken token)
    {
        while (!reader.EndOfStream && !token.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(token);
            if (!string.IsNullOrWhiteSpace(line)) onLine(line);
        }
    }
}

public sealed class PipelineJobService
{
    private readonly PipelinePaths _paths;
    private readonly ProcessRunner _processRunner;
    private readonly JsonSerializerOptions _json;
    private readonly ConcurrentDictionary<string, PipelineJob> _jobs = new();
    private readonly SemaphoreSlim _singleJob = new(1, 1);

    public PipelineJobService(PipelinePaths paths, ProcessRunner processRunner, JsonSerializerOptions json)
    {
        _paths = paths;
        _processRunner = processRunner;
        _json = json;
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

    public void Approve(string id, DecisionManifest decision)
    {
        PipelineJob job = Get(id);
        if (job.State != JobState.AwaitingApproval) throw new InvalidOperationException("任务当前不能确认。");
        if (!string.Equals(job.SourceSha256, decision.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(job.ProfileSha256, decision.ProfileSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("确认清单与本次审计指纹不一致。");
        if (string.IsNullOrWhiteSpace(job.AuditPath) || !File.Exists(job.AuditPath))
            throw new InvalidOperationException("审计报告不存在。");
        ArtPipelineProfile profile = _paths.LoadProfile(job.ProfileId, _json);
        if (decision.WriteBackSource && !profile.SourceWriteback.Enabled)
            throw new InvalidOperationException("此 Profile 未启用源 Blender 写回；请保持源文件只读或显式更新 Profile。 ");
        using (JsonDocument audit = JsonDocument.Parse(File.ReadAllText(job.AuditPath)))
        {
            if (audit.RootElement.TryGetProperty("fatalIssues", out JsonElement fatal) && fatal.GetArrayLength() > 0)
                throw new InvalidOperationException("审计存在不可覆盖的导出阻断项，请先修正 Profile 或源资产。");
            if (audit.RootElement.TryGetProperty("materialWarnings", out JsonElement warnings) &&
                warnings.GetArrayLength() > 0 && !decision.AcceptMaterialWarnings)
                throw new InvalidOperationException("请先检查并接受材质转换警告。");

            // A single exact Asset Library candidate is deterministic, just
            // like file-local exact Mesh/material deduplication.  Make it an
            // execution invariant instead of trusting a transient checkbox.
            // Ambiguous groups remain an explicit human review gate.
            if (audit.RootElement.TryGetProperty("libraryDuplicateGroups", out JsonElement libraryGroups))
            {
                HashSet<string> approved = decision.ApprovedLibraryDuplicateGroups.ToHashSet(StringComparer.Ordinal);
                foreach (JsonElement group in libraryGroups.EnumerateArray())
                {
                    bool unique = group.TryGetProperty("uniqueCandidate", out JsonElement uniqueProperty)
                        ? uniqueProperty.GetBoolean()
                        : group.TryGetProperty("candidates", out JsonElement candidates) &&
                          candidates.GetArrayLength() == 1;
                    if (unique && group.TryGetProperty("id", out JsonElement groupId) &&
                        !string.IsNullOrWhiteSpace(groupId.GetString()))
                        approved.Add(groupId.GetString()!);
                }
                decision.ApprovedLibraryDuplicateGroups = approved.OrderBy(value => value).ToList();
            }
        }
        string path = Path.Combine(JobDirectory(job), "decision.json");
        WriteJsonAtomic(path, decision);
        job.DecisionPath = path;
        job.WriteBackSource = decision.WriteBackSource;
        Transition(job, JobState.Approved, "已确认，等待执行");
    }

    public PipelineJob SyncMeshCountContractsAndReaudit(string id, MeshCountContractSyncRequest request)
    {
        PipelineJob job = Get(id);
        if (job.State != JobState.AwaitingApproval)
            throw new InvalidOperationException("只能同步正在等待确认的审计任务。");
        if (request.AssetIds.Count == 0 && request.RemoveEmptyAssetIds.Count == 0)
            throw new InvalidOperationException("请至少选择一个结构合同差异。");
        if (!string.Equals(job.SourceSha256, request.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(job.ProfileSha256, request.ProfileSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("结构差异清单与当前审计指纹不一致，请重新审计。");
        if (string.IsNullOrWhiteSpace(job.AuditPath) || !File.Exists(job.AuditPath))
            throw new InvalidOperationException("审计报告不存在。");

        if (!_singleJob.Wait(0))
            throw new InvalidOperationException("其他 Blender/Unity 任务正在执行，请等待完成后再同步 Profile。");
        try
        {
            string profilePath = _paths.GetProfilePath(job.ProfileId);
            ArtPipelineProfile currentProfile = _paths.LoadProfile(job.ProfileId, _json);
            string sourcePath = _paths.ResolveRepositoryPath(currentProfile.SourceBlend, true);
            if (!string.Equals(PipelinePaths.Sha256File(sourcePath), job.SourceSha256,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(PipelinePaths.Sha256File(profilePath), job.ProfileSha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("源 Blender 或 Profile 已变化，旧差异不能写入，请重新审计。");

            using JsonDocument audit = JsonDocument.Parse(File.ReadAllText(job.AuditPath));
            if (!audit.RootElement.TryGetProperty("meshCountContractDrifts", out JsonElement driftArray))
                throw new InvalidOperationException("审计报告不包含可同步的 Mesh 数量差异。");
            Dictionary<string, int> available = driftArray.EnumerateArray().ToDictionary(
                item => item.GetProperty("assetId").GetString() ?? "",
                item => item.GetProperty("actual").GetInt32(),
                StringComparer.Ordinal);
            string[] selected = request.AssetIds.Distinct(StringComparer.Ordinal).ToArray();
            string[] unknown = selected.Where(assetId => !available.ContainsKey(assetId)).ToArray();
            if (unknown.Length > 0)
                throw new InvalidOperationException("差异已变化或不存在：" + string.Join("、", unknown));
            if (selected.Any(assetId => available[assetId] <= 0))
                throw new InvalidOperationException("不能把 expectedMeshCount 同步为 0；请修正或删除资产条目。");
            HashSet<string> removable = audit.RootElement.TryGetProperty("emptyAssetContracts", out JsonElement emptyArray)
                ? emptyArray.EnumerateArray()
                    .Select(item => item.GetProperty("assetId").GetString() ?? "")
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            string[] removeSelected = request.RemoveEmptyAssetIds.Distinct(StringComparer.Ordinal).ToArray();
            string[] nonEmpty = removeSelected.Where(assetId => !removable.Contains(assetId)).ToArray();
            if (nonEmpty.Length > 0)
                throw new InvalidOperationException("只能移除当次审计确认为空的资产合同：" + string.Join("、", nonEmpty));

            JsonNode profileNode = JsonNode.Parse(File.ReadAllText(profilePath))
                ?? throw new InvalidOperationException("无法解析 Profile JSON。");
            JsonArray assets = profileNode["assets"]?.AsArray()
                ?? throw new InvalidOperationException("Profile 缺少 assets 数组。");
            foreach (string assetId in selected)
            {
                JsonObject? asset = assets.OfType<JsonObject>().FirstOrDefault(item =>
                    string.Equals(item["assetId"]?.GetValue<string>(), assetId, StringComparison.Ordinal));
                if (asset is null) throw new InvalidOperationException($"Profile 中找不到资产 {assetId}。");
                asset["expectedMeshCount"] = available[assetId];
            }
            foreach (string assetId in removeSelected)
            {
                JsonObject? asset = assets.OfType<JsonObject>().FirstOrDefault(item =>
                    string.Equals(item["assetId"]?.GetValue<string>(), assetId, StringComparison.Ordinal));
                if (asset is null) throw new InvalidOperationException($"Profile 中找不到资产 {assetId}。");
                assets.Remove(asset);
            }

            string updatedJson = profileNode.ToJsonString(_json) + Environment.NewLine;
            ArtPipelineProfile updatedProfile = JsonSerializer.Deserialize<ArtPipelineProfile>(updatedJson, _json)
                ?? throw new InvalidOperationException("更新后的 Profile 无法反序列化。");
            _paths.ValidateProfile(updatedProfile);
            string temporary = profilePath + ".tmp";
            File.WriteAllText(temporary, updatedJson, Encoding.UTF8);
            File.Move(temporary, profilePath, overwrite: true);
            Transition(job, JobState.Cancelled,
                $"已同步 {selected.Length} 个 Mesh 数量合同、移除 {removeSelected.Length} 个空资产合同；旧审计已失效");
        }
        finally { _singleJob.Release(); }

        return StartAudit(job.ProfileId, job.CaptureReferenceRender);
    }

    public async Task<PipelineJob> StandardizeMeshGroupsAndReauditAsync(
        string id, MeshGroupStandardizationRequest request, CancellationToken token)
    {
        PipelineJob job = Get(id);
        if (job.State != JobState.AwaitingApproval)
            throw new InvalidOperationException("只能标准化正在等待确认的审计任务。");
        string[] selectedGroupIds = request.GroupIds
            .Where(groupId => !string.IsNullOrWhiteSpace(groupId))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (selectedGroupIds.Length == 0)
            throw new InvalidOperationException("请至少选择一个低置信 Mesh 候选组。");
        if (!string.Equals(job.SourceSha256, request.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(job.ProfileSha256, request.ProfileSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("候选清单与当前审计指纹不一致，请重新审计。");
        if (string.IsNullOrWhiteSpace(job.AuditPath) || !File.Exists(job.AuditPath))
            throw new InvalidOperationException("审计报告不存在。");

        if (!await _singleJob.WaitAsync(0, token))
            throw new InvalidOperationException("其他 Blender/Unity 任务正在执行，请等待完成后再标准化。");
        MeshStandardizationPaths? paths = null;
        try
        {
            ArtPipelineProfile profile = _paths.LoadProfile(job.ProfileId, _json);
            if (!profile.SourceWriteback.Enabled)
                throw new InvalidOperationException("此 Profile 未授权写回源 Blender，不能执行标准化。");
            string profilePath = _paths.GetProfilePath(job.ProfileId);
            string sourcePath = _paths.ResolveRepositoryPath(profile.SourceBlend, true);
            if (!string.Equals(PipelinePaths.Sha256File(sourcePath), job.SourceSha256,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(PipelinePaths.Sha256File(profilePath), job.ProfileSha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("源 Blender 或 Profile 已变化，旧候选不能执行，请重新审计。");

            using JsonDocument audit = JsonDocument.Parse(File.ReadAllText(job.AuditPath));
            if (!audit.RootElement.TryGetProperty("lowConfidenceGroups", out JsonElement lowGroups))
                throw new InvalidOperationException("审计报告不包含低置信 Mesh 候选组。");
            Dictionary<string, string[]> available = lowGroups.EnumerateArray().ToDictionary(
                group => group.GetProperty("id").GetString() ?? "",
                group => group.GetProperty("members").EnumerateArray()
                    .Select(member => member.GetString() ?? "")
                    .Where(member => !string.IsNullOrWhiteSpace(member))
                    .ToArray(),
                StringComparer.Ordinal);
            HashSet<string> geometryShareable = lowGroups.EnumerateArray()
                .Where(group => group.TryGetProperty("geometryShareable", out JsonElement shareable) &&
                                shareable.ValueKind == JsonValueKind.True)
                .Select(group => group.GetProperty("id").GetString() ?? "")
                .Where(groupId => !string.IsNullOrWhiteSpace(groupId))
                .ToHashSet(StringComparer.Ordinal);
            string[] unknown = selectedGroupIds.Where(groupId => !available.ContainsKey(groupId)).ToArray();
            if (unknown.Length > 0)
                throw new InvalidOperationException("候选已变化或不存在：" + string.Join("、", unknown));
            string[] notShareable = selectedGroupIds.Where(groupId => !geometryShareable.Contains(groupId)).ToArray();
            if (notShareable.Length > 0)
                throw new InvalidOperationException(
                    "以下候选只有尺寸/面数相似，但几何、UV 或颜色属性并不一致，不能执行共享 Mesh："
                    + string.Join("、", notShareable) + "。它们仅供人工/AI 判断，不会写回源文件。");
            string[] objectNames = selectedGroupIds.SelectMany(groupId => available[groupId])
                .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            if (objectNames.Length < 2)
                throw new InvalidOperationException("标准化至少需要两个 Mesh 对象。");

            var selectedGroups = selectedGroupIds
                .OrderBy(groupId => groupId, StringComparer.Ordinal)
                .Select(groupId =>
                {
                    string fingerprint = Convert.ToHexString(SHA256.HashData(
                            Encoding.UTF8.GetBytes(groupId)))
                        .ToLowerInvariant()[..12];
                    return new
                    {
                        id = groupId,
                        meshName = "SIMDM_SHARED_" + fingerprint,
                        objects = available[groupId].Distinct(StringComparer.Ordinal)
                            .OrderBy(name => name, StringComparer.Ordinal).ToArray()
                    };
                }).ToArray();
            string[] overlaps = selectedGroups.SelectMany(group => group.objects)
                .GroupBy(name => name, StringComparer.Ordinal)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .OrderBy(name => name, StringComparer.Ordinal).ToArray();
            if (overlaps.Length > 0)
                throw new InvalidOperationException(
                    "同一对象出现在多个候选组中，不能安全地批量标准化：" + string.Join("、", overlaps));

            paths = _paths.GetMeshStandardizationPaths(profile, job.Id, DateTimeOffset.Now);
            string backupPath = _paths.ResolveRepositoryPath(paths.BackupRelativePath);
            string reportPath = _paths.ResolveRepositoryPath(paths.ReportRelativePath);
            string objectListPath = _paths.ResolveRepositoryPath(paths.ObjectListRelativePath);
            WriteJsonAtomic(objectListPath, selectedGroups);

            Transition(job, JobState.ProcessingBlender,
                $"逐组验证并原子标准化 {selectedGroups.Length} 组 Mesh 候选");
            int exit = await _processRunner.RunAsync(_paths.BlenderExecutable,
                new[] { "-b", sourcePath, "--python-exit-code", "1", "--python", _paths.MeshStandardizationScript, "--",
                    "--groups-json", objectListPath,
                    "--expected-source-sha256", job.SourceSha256,
                    "--backup", backupPath, "--report", reportPath },
                _paths.RepositoryRoot, line => Log(job, line), token);
            if (exit != 0 || !File.Exists(backupPath) || !File.Exists(reportPath))
            {
                string detail;
                lock (job.Logs)
                    detail = job.Logs.LastOrDefault(line =>
                        line.Contains("RuntimeError:", StringComparison.Ordinal) ||
                        line.Contains("JSONDecodeError:", StringComparison.Ordinal)) ?? "未收到 Blender 详细诊断";
                throw new InvalidOperationException(
                    $"Mesh 标准化失败，退出码 {exit}；只有通过全部精确校验时才会修改源文件。"
                    + $"若校验阶段已生成备份则会保留。详细原因：{detail}");
            }
            using JsonDocument report = JsonDocument.Parse(File.ReadAllText(reportPath));
            JsonElement root = report.RootElement;
            string before = root.GetProperty("sourceSha256Before").GetString() ?? "";
            string backupSha = root.GetProperty("backupSha256").GetString() ?? "";
            string after = root.GetProperty("sourceSha256After").GetString() ?? "";
            if (!string.Equals(before, job.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(backupSha, job.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(after) ||
                !string.Equals(PipelinePaths.Sha256File(backupPath), job.SourceSha256,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(PipelinePaths.Sha256File(sourcePath), after, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Mesh 标准化后的源文件、备份或报告校验失败。");
            job.SourceBackupPath = paths.BackupRelativePath;
            job.SourceWritebackReportPath = paths.ReportRelativePath;
            job.SourceSha256AfterWriteback = after;
            Transition(job, JobState.Cancelled,
                $"已逐组标准化 {selectedGroups.Length} 组、共 {objectNames.Length} 个 Mesh 对象；"
                + $"旧审计已失效，备份：{paths.BackupRelativePath}");
        }
        catch (Exception error)
        {
            if (job.State == JobState.ProcessingBlender)
            {
                job.Error = error.Message;
                Transition(job, JobState.AwaitingApproval, "Mesh 标准化验证未通过；源文件未被强制合并");
            }
            throw;
        }
        finally { _singleJob.Release(); }

        PipelineJob replacement = StartAudit(job.ProfileId, job.CaptureReferenceRender);
        if (paths is not null)
        {
            replacement.SourceBackupPath = paths.BackupRelativePath;
            replacement.SourceWritebackReportPath = paths.ReportRelativePath;
        }
        return replacement;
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

    public bool HasFreshUnityHeartbeat()
    {
        if (!File.Exists(_paths.HeartbeatPath)) return false;
        return DateTime.UtcNow - File.GetLastWriteTimeUtc(_paths.HeartbeatPath) < TimeSpan.FromSeconds(8);
    }

    public bool HasLiveUnityEditorProcess()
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

    public async Task RegisterAssetLibraryAsync(CancellationToken token)
    {
        await _singleJob.WaitAsync(token);
        try
        {
            string relative = Path.Combine("Blender", "AssetLibrary", "SimDM");
            string directory = _paths.ResolveRepositoryPath(relative);
            Directory.CreateDirectory(directory);
            bool registered = false;
            int exit = await _processRunner.RunAsync(_paths.BlenderExecutable,
                new[] { "-b", "--python-exit-code", "1", "--python", _paths.BlenderScript, "--", "register-library", "--directory", relative },
                _paths.RepositoryRoot, line =>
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
            int exit = await _processRunner.RunAsync(_paths.BlenderExecutable, auditArguments,
                _paths.RepositoryRoot, line => Log(job, line), job.Cancellation.Token);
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
        string? queuedRequest = null;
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
            int blenderExit = await _processRunner.RunAsync(_paths.BlenderExecutable,
                new[] { "-b", sourcePath, "--python-exit-code", "1", "--python", _paths.BlenderScript, "--", "execute", "--profile", profilePath,
                    "--decision", job.DecisionPath, "--audit", job.AuditPath!, "--handoff", handoff },
                _paths.RepositoryRoot, line => Log(job, line), job.Cancellation.Token);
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
                int writebackExit = await _processRunner.RunAsync(_paths.BlenderExecutable,
                    new[] { "-b", sourcePath, "--python-exit-code", "1", "--python", _paths.BlenderScript, "--", "write-source",
                        "--profile", profilePath, "--decision", job.DecisionPath, "--audit", job.AuditPath!,
                        "--backup", writeback.BackupRelativePath, "--report", writeback.ReportRelativePath },
                    _paths.RepositoryRoot, line => Log(job, line), job.Cancellation.Token);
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

            bool freshUnityHeartbeat = HasFreshUnityHeartbeat();
            bool liveUnityEditor = freshUnityHeartbeat || HasLiveUnityEditorProcess();
            string unityStage = freshUnityHeartbeat
                ? "Unity Editor 正在处理"
                : liveUnityEditor
                    ? "Unity Editor 已打开但心跳暂停；等待解锁或恢复"
                    : "Unity batchmode 正在处理";
            Transition(job, JobState.ProcessingUnity, unityStage);
            if (liveUnityEditor)
            {
                queuedRequest = Path.Combine(_paths.QueueRoot, job.Id + ".json");
                File.Copy(unityRequestPath, queuedRequest, overwrite: true);
                await WaitForUnityResult(job, unityResultPath, unityStatusPath, job.Cancellation.Token);
            }
            else
            {
                int unityExit = await _processRunner.RunAsync(_paths.UnityExecutable,
                    new[] { "-batchmode", "-quit", "-projectPath", _paths.RepositoryRoot,
                        "-executeMethod", "SimDM.EditorTools.ArtPipeline.ArtPipelineBatch.RunFromCommandLine",
                        "-artPipelineJob", unityRequestPath, "-logFile", "-" },
                    _paths.RepositoryRoot, line => Log(job, line), job.Cancellation.Token);
                if (unityExit != 0) throw new InvalidOperationException($"Unity batchmode 失败，退出码 {unityExit}。");
            }
            ValidateUnityResult(unityResultPath);
            Transition(job, JobState.Completed, "全部完成");
        }
        catch (OperationCanceledException) { Transition(job, JobState.Cancelled, "已取消"); }
        catch (Exception error) { Fail(job, error); }
        finally
        {
            if (queuedRequest != null && File.Exists(queuedRequest)) File.Delete(queuedRequest);
            if (acquired) _singleJob.Release();
        }
    }

    private async Task WaitForUnityResult(PipelineJob job, string result, string status, CancellationToken token)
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
                            job.Stage = stageElement.GetString()!;
                            job.UpdatedAt = DateTimeOffset.UtcNow;
                        }
                    }
                    catch (JsonException) { }
                    Log(job, "[Unity] " + current);
                }
            }
            await Task.Delay(500, token);
        }
    }

    private static void ValidateUnityResult(string resultPath)
    {
        if (!File.Exists(resultPath)) throw new FileNotFoundException("Unity 未生成结果文件。", resultPath);
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(resultPath));
        if (!json.RootElement.TryGetProperty("success", out JsonElement success) || !success.GetBoolean())
        {
            string error = json.RootElement.TryGetProperty("error", out JsonElement e) ? e.GetString() ?? "未知错误" : "未知错误";
            throw new InvalidOperationException("Unity 处理失败：" + error);
        }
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
    }

    private void Fail(PipelineJob job, Exception error)
    {
        job.Error = error.Message;
        Transition(job, JobState.Failed, "失败");
        Log(job, error.ToString());
    }

    private void WriteJsonAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, _json), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }
}
