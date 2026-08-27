using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SimDM.ArtPipelineLab;

/// <summary>
/// Discovers saved Blender documents through their visible macOS window titles.
/// The service deliberately maps titles only to files inside this repository: a
/// web request can never turn an arbitrary path on the machine into a Profile.
/// </summary>
public sealed class BlenderSessionService
{
    private static readonly Regex BlendWindowTitle = new(
        @"(?<file>[^/\\:]+\.blend)(?:\s*-\s*Blender.*)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly PipelinePaths _paths;
    private readonly JsonSerializerOptions _json;

    public BlenderSessionService(PipelinePaths paths, JsonSerializerOptions json)
    {
        _paths = paths;
        _json = json;
    }

    public async Task<BlenderSessionDiscoveryResponse> DiscoverAsync(CancellationToken cancellationToken)
    {
        var response = new BlenderSessionDiscoveryResponse
        {
            RepositoryCandidates = FindRepositorySourceBlends()
                .Select(source => new BlenderSessionCandidate
                {
                    FileName = Path.GetFileName(source),
                    SourceBlend = source,
                    Eligible = true,
                    ExistingProfileId = FindExistingProfile(source),
                    Status = "仓库中的已保存源文件（当前窗口识别不可用时可手动选择）。",
                }).ToList(),
        };
        if (!OperatingSystem.IsMacOS())
        {
            response.Warning = "当前自动识别仅支持 macOS；请使用仓库内已保存的 .blend 创建 Profile。";
            return response;
        }

        const string script = """
            tell application "System Events"
                set outputLines to {}
                repeat with p in (every process whose name is "Blender")
                    set processId to (unix id of p) as text
                    repeat with w in windows of p
                        set end of outputLines to processId & tab & (name of w as text)
                    end repeat
                end repeat
                set AppleScript's text item delimiters to linefeed
                return outputLines as text
            end tell
            """;
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "/usr/bin/osascript",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };
            process.StartInfo.ArgumentList.Add("-e");
            process.StartInfo.ArgumentList.Add(script);
            process.Start();
            string stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            string stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0)
            {
                response.Warning = "无法读取 Blender 窗口。请允许 ArtPipelineLab 使用辅助功能，或手动选择已保存的 .blend。";
                response.Diagnostic = stderr.Trim();
                return response;
            }

            foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string[] parts = line.Split('\t', 2);
                string title = parts.Length == 2 ? parts[1] : parts[0];
                Match match = BlendWindowTitle.Match(title);
                if (!match.Success) continue;
                string fileName = match.Groups["file"].Value;
                List<string> matches = FindRepositoryBlendFiles(fileName);
                response.Sessions.Add(new BlenderSessionCandidate
                {
                    ProcessId = parts.Length == 2 ? parts[0] : "",
                    WindowTitle = title,
                    FileName = fileName,
                    SourceBlend = matches.Count == 1 ? matches[0] : "",
                    Eligible = matches.Count == 1 && IsProfileSourceEligible(matches[0]),
                    ExistingProfileId = matches.Count == 1 ? FindExistingProfile(matches[0]) : "",
                    Status = matches.Count switch
                    {
                        0 => "此窗口文件不在仓库 Blender/ 目录，不能创建 Profile。",
                        > 1 => "同名 .blend 在仓库中有多个候选，请改名或用手动路径选择。",
                        _ when !IsProfileSourceEligible(matches[0]) => "这是 Backup、Processed 或 Asset Library 文件；请打开正式源文件。",
                        _ => "可用于新 Profile。",
                    },
                });
            }
            response.Sessions = response.Sessions
                .GroupBy(item => item.SourceBlend.Length > 0 ? item.SourceBlend : item.WindowTitle, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).OrderBy(item => item.FileName, StringComparer.OrdinalIgnoreCase).ToList();
            if (response.Sessions.Count == 0 && string.IsNullOrWhiteSpace(response.Warning))
                response.Warning = "没有发现已保存的 Blender 场景。请先保存 .blend，再点击识别。";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            response.Warning = "读取 Blender 会话失败；可改用手动路径创建 Profile。";
            response.Diagnostic = error.Message;
        }
        return response;
    }

    public ProfileBootstrapResponse CreateDraft(ProfileBootstrapRequest request)
    {
        string sourceBlend = NormalizeEligibleSourceBlend(request.SourceBlend);
        string profileId = string.IsNullOrWhiteSpace(request.ProfileId)
            ? DeriveProfileId(sourceBlend) : NormalizeProfileId(request.ProfileId);
        string profilePath = _paths.GetProfilePath(profileId);
        if (File.Exists(profilePath))
            throw new InvalidOperationException($"Profile 已存在：{profileId}。请选择另一个 Profile ID。");

        string packId = string.IsNullOrWhiteSpace(request.PackId)
            ? DerivePackId(sourceBlend) : NormalizePackId(request.PackId);
        if (Directory.EnumerateFiles(_paths.ProfilesRoot, "*.json").Any(path =>
        {
            try { return string.Equals(_paths.LoadProfile(Path.GetFileNameWithoutExtension(path), _json).PackId, packId, StringComparison.Ordinal); }
            catch { return false; }
        }))
            throw new InvalidOperationException($"packId 已存在：{packId}。每个房间必须使用独立 packId。");

        (int metersX, int metersZ) = InferFootprint(sourceBlend);
        string displayName = string.IsNullOrWhiteSpace(request.DisplayName)
            ? DeriveDisplayName(sourceBlend, metersX, metersZ) : request.DisplayName.Trim();
        string roomStem = packId;
        var profile = new ArtPipelineProfile
        {
            PackId = packId,
            DisplayName = displayName,
            SourceBlend = sourceBlend,
            ProcessedBlend = $"Blender/Processed/{Path.GetFileNameWithoutExtension(sourceBlend)}_processed.blend",
            AssetLibraryBlend = $"Blender/AssetLibrary/SimDM/{roomStem}.blend",
            // New rooms start with source writeback enabled, but the page still
            // requires an explicit post-audit checkbox and creates a backup.
            SourceWriteback = new SourceWritebackProfile { Enabled = true },
            Unity = new UnityOutputProfile
            {
                ModelRoot = $"Assets/Resources/Model/{roomStem}",
                TextureRoot = $"Assets/Textures/{roomStem}",
                MaterialRoot = $"Assets/Materials/{roomStem}",
                PrefabRoot = $"Assets/Resources/Prefab/{roomStem}",
                ArtShellPrefab = $"Assets/Resources/Prefab/{roomStem}/PF_Room_{roomStem}_ArtShell.prefab",
                ValidationScene = $"Assets/Scenes/ArtValidation/{roomStem}/SCN_ArtValidation_{roomStem}.unity",
                EdgarPrefab = $"Assets/Resources/Level/ArtPipeline/PF_RoomTemplate_{roomStem}.prefab",
            },
            Room = new RoomProfile { SizeMeters = new Float3(metersX, 3.2f, metersZ) },
            Render = new RenderProfile
            {
                Lightmapper = "GPU",
                PortableLighting = new PortableLightingProfile { Enabled = false },
            },
            Lookdev = new LookdevCaptureProfile { CaptureReference = true, ReferenceMaxDimension = 1024 },
            Edgar = new EdgarProfile { Enabled = false },
        };
        _paths.ValidateProfile(profile);
        string temporary = profilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(profile, _json) + Environment.NewLine);
        File.Move(temporary, profilePath);
        return new ProfileBootstrapResponse
        {
            ProfileId = profileId,
            SourceBlend = sourceBlend,
            PackId = packId,
            Message = "已建立安全草稿 Profile。先执行只读审计；确认资产、门和 Edgar 占用格后再启用完整房间/私有烘焙。",
        };
    }

    private List<string> FindRepositoryBlendFiles(string fileName)
    {
        string root = Path.Combine(_paths.RepositoryRoot, "Blender");
        return Directory.EnumerateFiles(root, "*.blend", SearchOption.AllDirectories)
            .Where(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(_paths.RepositoryRoot, path).Replace(Path.DirectorySeparatorChar, '/'))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<string> FindRepositorySourceBlends()
    {
        string root = Path.Combine(_paths.RepositoryRoot, "Blender");
        return Directory.EnumerateFiles(root, "*.blend", SearchOption.TopDirectoryOnly)
            .Select(path => Path.GetRelativePath(_paths.RepositoryRoot, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(IsProfileSourceEligible).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsProfileSourceEligible(string sourceBlend) =>
        !sourceBlend.StartsWith("Blender/Backups/", StringComparison.OrdinalIgnoreCase) &&
        !sourceBlend.StartsWith("Blender/Processed/", StringComparison.OrdinalIgnoreCase) &&
        !sourceBlend.StartsWith("Blender/AssetLibrary/", StringComparison.OrdinalIgnoreCase);

    private string NormalizeEligibleSourceBlend(string sourceBlend)
    {
        string normalized = (sourceBlend ?? "").Replace('\\', '/').TrimStart('/');
        if (!normalized.EndsWith(".blend", StringComparison.OrdinalIgnoreCase) || !IsProfileSourceEligible(normalized))
            throw new InvalidOperationException("只能为仓库 Blender/ 下的正式 .blend 源文件创建 Profile；Backup、Processed 与 Asset Library 不允许。");
        _paths.ResolveRepositoryPath(normalized, true);
        if (!normalized.StartsWith("Blender/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Profile 源文件必须位于仓库 Blender/ 目录。");
        return normalized;
    }

    private string FindExistingProfile(string sourceBlend)
    {
        foreach (string path in Directory.EnumerateFiles(_paths.ProfilesRoot, "*.json"))
        {
            try
            {
                string id = Path.GetFileNameWithoutExtension(path);
                if (string.Equals(_paths.LoadProfile(id, _json).SourceBlend, sourceBlend, StringComparison.OrdinalIgnoreCase)) return id;
            }
            catch { /* Invalid profiles are handled by the regular profile list. */ }
        }
        return "";
    }

    private static string DeriveProfileId(string sourceBlend)
    {
        string stem = Path.GetFileNameWithoutExtension(sourceBlend);
        stem = Regex.Replace(stem, @"_v\d+$", "", RegexOptions.IgnoreCase);
        return NormalizeProfileId(Regex.Replace(stem, "([a-z0-9])([A-Z])", "$1_$2")
            .Replace("-", "_").Replace(" ", "_").ToLowerInvariant());
    }

    private static string NormalizeProfileId(string value)
    {
        string id = value.Trim().ToLowerInvariant();
        if (!Regex.IsMatch(id, "^[a-z0-9_]{3,80}$"))
            throw new InvalidOperationException("Profile ID 只能使用 3–80 个小写字母、数字或下划线。");
        return id;
    }

    private static string DerivePackId(string sourceBlend)
    {
        string stem = Regex.Replace(Path.GetFileNameWithoutExtension(sourceBlend), @"_v\d+$", "", RegexOptions.IgnoreCase);
        string[] parts = stem.Split(new[] { '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        string result = string.Concat(parts.Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
        return NormalizePackId(result);
    }

    private static string NormalizePackId(string value)
    {
        string packId = value.Trim();
        if (!Regex.IsMatch(packId, "^[A-Za-z][A-Za-z0-9]{2,80}$"))
            throw new InvalidOperationException("packId 必须为 3–81 位 ASCII PascalCase/字母数字标识。");
        return packId;
    }

    private static (int X, int Z) InferFootprint(string sourceBlend)
    {
        Match match = Regex.Match(Path.GetFileNameWithoutExtension(sourceBlend), @"(?<x>\d+)x(?<z>\d+)", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups["x"].Value, out int x) && int.TryParse(match.Groups["z"].Value, out int z)
            ? (x, z) : (10, 10);
    }

    private static string DeriveDisplayName(string sourceBlend, int x, int z) =>
        $"{Path.GetFileNameWithoutExtension(sourceBlend).Replace('_', ' ')}（草稿 {x}×{z}）";
}

public sealed class BlenderSessionDiscoveryResponse
{
    public List<BlenderSessionCandidate> Sessions { get; set; } = new();
    public List<BlenderSessionCandidate> RepositoryCandidates { get; set; } = new();
    public string Warning { get; set; } = "";
    public string Diagnostic { get; set; } = "";
}

public sealed class BlenderSessionCandidate
{
    public string ProcessId { get; set; } = "";
    public string WindowTitle { get; set; } = "";
    public string FileName { get; set; } = "";
    public string SourceBlend { get; set; } = "";
    public bool Eligible { get; set; }
    public string ExistingProfileId { get; set; } = "";
    public string Status { get; set; } = "";
}

public sealed class ProfileBootstrapRequest
{
    public string SourceBlend { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string PackId { get; set; } = "";
    public string DisplayName { get; set; } = "";
}

public sealed class ProfileBootstrapResponse
{
    public string ProfileId { get; set; } = "";
    public string SourceBlend { get; set; } = "";
    public string PackId { get; set; } = "";
    public string Message { get; set; } = "";
}
