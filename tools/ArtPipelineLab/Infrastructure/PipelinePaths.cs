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
    public string ProblemLogPath => Path.Combine(RuntimeRoot, "workbench-problems.jsonl");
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
        if (!string.IsNullOrWhiteSpace(profile.EnvironmentType) &&
            !new[] { "Hospital", "Generic" }.Contains(profile.EnvironmentType, StringComparer.Ordinal))
            throw new InvalidOperationException("environmentType 仅支持 Hospital 或 Generic。");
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
        if (profile.BoundaryFacade.Enabled)
        {
            ResolveRepositoryPath(profile.BoundaryFacade.DefaultCellPrefab, true);
            foreach (BoundaryFacadeOverrideProfile item in profile.BoundaryFacade.Overrides)
            {
                if (!new[] { "North", "East", "South", "West" }
                    .Contains(item.Direction, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException("boundaryFacade override 的方向无效：" + item.Direction);
                ResolveRepositoryPath(item.Prefab, true);
            }
        }
        if (profile.Assets.GroupBy(x => x.AssetId, StringComparer.Ordinal).Any(x => x.Count() > 1))
            throw new InvalidOperationException("Profile 中 assetId 必须唯一。");
        PortableLightingProfile portable = profile.Render.PortableLighting;
        DecalBatchingProfile decalBatching = profile.Render.DecalBatching;
        if (decalBatching.MinimumInstanceCount < 2 || decalBatching.MinimumInstanceCount > 512)
            throw new InvalidOperationException("decalBatching.minimumInstanceCount 必须为 2–512。 ");
        if (decalBatching.ExcludeMaterialClasses.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("decalBatching.excludeMaterialClasses 不能包含空分类。 ");
        SceneMeshBatchingProfile sceneMeshBatching = profile.Render.SceneMeshBatching;
        if (sceneMeshBatching.MinimumRendererCount < 2 || sceneMeshBatching.MinimumRendererCount > 512)
            throw new InvalidOperationException("sceneMeshBatching.minimumRendererCount 必须为 2–512。 ");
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
            // Room contents can be discovered from Blender metadata. Validate
            // the actual scope during audit and again before Unity mutation,
            // not against this optional list of explicit Profile assets.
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
                !profile.MaterialClasses.ContainsKey(materialOverride.MaterialClass) && materialOverride.MaterialClass is not ("Glass" or "Metal"))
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
