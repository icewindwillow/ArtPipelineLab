using System.Text.Json;
using System.Text.Json.Serialization;
using SimDM.ArtPipelineLab;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
};
json.Converters.Add(new JsonStringEnumConverter());

if (args.Contains("--cli-auto", StringComparer.OrdinalIgnoreCase))
{
    Environment.ExitCode = await ArtPipelineCli.RunSafeAutoAsync(args, json);
    return;
}

if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
{
    RunSelfTests(json);
    return;
}

string toolRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../.."));
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = toolRoot,
    WebRootPath = Path.Combine(toolRoot, "wwwroot"),
});
builder.Services.AddSingleton(json);
builder.Services.AddSingleton<PipelinePaths>();
builder.Services.AddSingleton<ProcessRunner>();
builder.Services.AddSingleton<PipelineJobService>();
builder.Services.AddSingleton<BlenderSessionService>();
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/profiles", (PipelinePaths paths) =>
{
    var profiles = Directory.EnumerateFiles(paths.ProfilesRoot, "*.json")
        .Select(path =>
        {
            string id = Path.GetFileNameWithoutExtension(path);
            try
            {
                ArtPipelineProfile profile = paths.LoadProfile(id, json);
                return new { id, profile.PackId, profile.DisplayName, profile.SourceBlend,
                    sourceWritebackEnabled = profile.SourceWriteback.Enabled,
                    lightmapper = profile.Render.Lightmapper,
                    portableLightingEnabled = profile.Render.PortableLighting.Enabled,
                    portableLightingMode = profile.Render.PortableLighting.Mode,
                    portableLightingRotationPolicy = profile.Render.PortableLighting.RotationPolicy,
                    portableLightingIncludeDirectionalMap = profile.Render.PortableLighting.IncludeDirectionalMap,
                    portableLightingIncludeShadowMask = profile.Render.PortableLighting.IncludeShadowMask,
                    portableLightingIncludeReflectionCubemap = profile.Render.PortableLighting.IncludeReflectionCubemap,
                    portableLightingTransparentPolicy = profile.Render.PortableLighting.TransparentPolicy,
                    portableLightingDynamicObjectPolicy = profile.Render.PortableLighting.DynamicObjectPolicy,
                    edgarEnabled = profile.Edgar.Enabled,
                    valid = true, error = (string?)null };
            }
            catch (Exception error)
            {
                return new { id, PackId = "", DisplayName = id, SourceBlend = "", sourceWritebackEnabled = false,
                    lightmapper = "", portableLightingEnabled = false, portableLightingMode = "",
                    portableLightingRotationPolicy = "", portableLightingIncludeDirectionalMap = false,
                    portableLightingIncludeShadowMask = false, portableLightingIncludeReflectionCubemap = false,
                    portableLightingTransparentPolicy = "", portableLightingDynamicObjectPolicy = "",
                    edgarEnabled = false,
                    valid = false, error = (string?)error.Message };
            }
        })
        .OrderBy(x => x.DisplayName)
        .ToArray();
    return Results.Json(profiles, json);
});

// The visible Blender app remains the author's source of truth, but jobs are
// deliberately profile-driven.  This endpoint bridges the two without ever
// accepting an arbitrary machine path: only saved .blend files under this
// repository can be returned.
app.MapGet("/api/blender/sessions", async (BlenderSessionService sessions, HttpContext context) =>
{
    try { return Results.Json(await sessions.DiscoverAsync(context.RequestAborted), json); }
    catch (OperationCanceledException) { return Results.StatusCode(499); }
});

app.MapPost("/api/profiles/bootstrap", (ProfileBootstrapRequest request, BlenderSessionService sessions) =>
{
    try { return Results.Json(sessions.CreateDraft(request), json, statusCode: StatusCodes.Status201Created); }
    catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
});

app.MapGet("/api/jobs", (PipelineJobService jobs) => Results.Json(jobs.Jobs, json));

app.MapPost("/api/jobs/audit", (AuditRequest request, PipelineJobService jobs) =>
{
    try { return Results.Json(jobs.StartAudit(request.ProfileId, request.CaptureReferenceRender), json, statusCode: StatusCodes.Status202Accepted); }
    catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
});

app.MapGet("/api/jobs/{id}", (string id, PipelineJobService jobs) =>
{
    try { return Results.Json(jobs.Get(id), json); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
});

app.MapGet("/api/jobs/{id}/audit", (string id, PipelineJobService jobs) =>
{
    try
    {
        PipelineJob job = jobs.Get(id);
        if (string.IsNullOrWhiteSpace(job.AuditPath) || !File.Exists(job.AuditPath)) return Results.NotFound();
        return Results.Text(File.ReadAllText(job.AuditPath), "application/json");
    }
    catch (KeyNotFoundException) { return Results.NotFound(); }
});

app.MapGet("/api/jobs/{id}/result", (string id, PipelineJobService jobs) =>
{
    try
    {
        PipelineJob job = jobs.Get(id);
        if (string.IsNullOrWhiteSpace(job.UnityResultPath) || !File.Exists(job.UnityResultPath)) return Results.NotFound();
        return Results.Text(File.ReadAllText(job.UnityResultPath), "application/json");
    }
    catch (KeyNotFoundException) { return Results.NotFound(); }
});

app.MapGet("/api/jobs/{id}/output/{*name}", (string id, string name, PipelineJobService jobs, PipelinePaths paths) =>
{
    try
    {
        PipelineJob job = jobs.Get(id);
        string normalized = (name ?? "").Replace('\\', '/');
        bool declared = string.Equals(job.SourceBackupPath, normalized, StringComparison.Ordinal) ||
                        string.Equals(job.SourceWritebackReportPath, normalized, StringComparison.Ordinal);
        if (!declared && !string.IsNullOrWhiteSpace(job.UnityResultPath) && File.Exists(job.UnityResultPath))
        {
            using JsonDocument result = JsonDocument.Parse(File.ReadAllText(job.UnityResultPath));
            declared = result.RootElement.TryGetProperty("outputs", out JsonElement outputs) &&
                       outputs.EnumerateArray().Any(item => string.Equals(item.GetString(), normalized, StringComparison.Ordinal));
        }
        if (!declared) return Results.NotFound();
        string target = paths.ResolveRepositoryPath(normalized, true);
        if (!File.Exists(target)) return Results.NotFound();
        return Results.File(target, fileDownloadName: Path.GetFileName(target), enableRangeProcessing: true);
    }
    catch { return Results.NotFound(); }
});

app.MapGet("/api/jobs/{id}/artifact/{*name}", (string id, string name, PipelineJobService jobs) =>
{
    try
    {
        PipelineJob job = jobs.Get(id);
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(job.AuditPath ?? "")!, "thumbnails"));
        string target = Path.GetFullPath(Path.Combine(root, name ?? ""));
        if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(target))
            return Results.NotFound();
        return Results.File(target, contentType: "image/png");
    }
    catch { return Results.NotFound(); }
});

app.MapPost("/api/jobs/{id}/approve", (string id, DecisionManifest decision, PipelineJobService jobs) =>
{
    try { jobs.Approve(id, decision); return Results.Ok(jobs.Get(id)); }
    catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
});

app.MapPost("/api/jobs/{id}/sync-mesh-count-contracts", (
    string id, MeshCountContractSyncRequest request, PipelineJobService jobs) =>
{
    try
    {
        PipelineJob replacement = jobs.SyncMeshCountContractsAndReaudit(id, request);
        return Results.Json(replacement, json, statusCode: StatusCodes.Status202Accepted);
    }
    catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
});

app.MapPost("/api/jobs/{id}/standardize-mesh-groups", async (
    string id, MeshGroupStandardizationRequest request, PipelineJobService jobs, HttpContext context) =>
{
    try
    {
        PipelineJob replacement = await jobs.StandardizeMeshGroupsAndReauditAsync(
            id, request, context.RequestAborted);
        return Results.Json(replacement, json, statusCode: StatusCodes.Status202Accepted);
    }
    catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
});

app.MapPost("/api/jobs/{id}/run", (string id, PipelineJobService jobs) =>
{
    try { jobs.StartRun(id); return Results.Accepted($"/api/jobs/{id}", jobs.Get(id)); }
    catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
});

app.MapDelete("/api/jobs/{id}", (string id, PipelineJobService jobs) =>
{
    try { jobs.Cancel(id); return Results.Ok(jobs.Get(id)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
});

app.MapGet("/api/jobs/{id}/events", async (string id, HttpContext context, PipelineJobService jobs) =>
{
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers.Connection = "keep-alive";
    context.Response.ContentType = "text/event-stream";
    string lastPayload = "";
    while (!context.RequestAborted.IsCancellationRequested)
    {
        PipelineJob job;
        try { job = jobs.Get(id); }
        catch { break; }
        string payload = JsonSerializer.Serialize(job, json);
        if (payload != lastPayload)
        {
            await context.Response.WriteAsync("event: job\n", context.RequestAborted);
            await context.Response.WriteAsync("data: " + payload.Replace("\n", "") + "\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            lastPayload = payload;
        }
        if (job.State is JobState.Completed or JobState.Failed or JobState.Cancelled) break;
        await Task.Delay(500, context.RequestAborted);
    }
});

app.MapGet("/api/health", (PipelinePaths paths, PipelineJobService jobs) => Results.Json(new
{
    ok = true,
    repository = paths.RepositoryRoot,
    blender = File.Exists(paths.BlenderExecutable),
    unity = File.Exists(paths.UnityExecutable),
    unityPath = paths.UnityExecutable,
    unityEditorConnected = jobs.HasFreshUnityHeartbeat(),
    unityEditorAlive = jobs.HasLiveUnityEditorProcess(),
}, json));

app.MapPost("/api/asset-library/register", async (PipelineJobService jobs, HttpContext context) =>
{
    try
    {
        await jobs.RegisterAssetLibraryAsync(context.RequestAborted);
        return Results.Ok(new { registered = true, name = "SimDM" });
    }
    catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
});

app.Urls.Add(Environment.GetEnvironmentVariable("ART_PIPELINE_LAB_URL") ?? "http://127.0.0.1:5182");
Console.WriteLine("Art Pipeline Lab: " + string.Join(", ", app.Urls));
await app.RunAsync();

static void RunSelfTests(JsonSerializerOptions json)
{
    var paths = new PipelinePaths();
    int passed = 0;
    void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("SELF_TEST_FAILED: " + name);
        passed++;
    }
    Check(Directory.Exists(paths.RepositoryRoot), "repository root");
    Check(paths.ResolveRepositoryPath("Assets").StartsWith(paths.RepositoryRoot, StringComparison.Ordinal), "safe relative path");
    bool escaped = false;
    try { paths.ResolveRepositoryPath("../outside"); } catch (InvalidOperationException) { escaped = true; }
    Check(escaped, "path traversal rejected");
    foreach (string profilePath in Directory.EnumerateFiles(paths.ProfilesRoot, "*.json"))
    {
        string id = Path.GetFileNameWithoutExtension(profilePath);
        ArtPipelineProfile profile = paths.LoadProfile(id, json);
        Check(profile.PackId.Length > 0, "profile " + id);
    }
    ArtPipelineProfile writebackProfile = paths.LoadProfile(
        Directory.EnumerateFiles(paths.ProfilesRoot, "*.json")
            .Select(path => Path.GetFileNameWithoutExtension(path)).First(), json);
    Check(writebackProfile.SourceWriteback.Enabled, "source writeback profile capability");
    SourceWritebackPaths writebackPaths = paths.GetSourceWritebackPaths(
        writebackProfile, "0123456789abcdef", new DateTimeOffset(2026, 8, 25, 12, 34, 56, TimeSpan.Zero));
    Check(writebackPaths.BackupRelativePath.StartsWith("Blender/Backups/ArtPipeline/", StringComparison.Ordinal),
        "source backup is repository scoped");
    Check(writebackPaths.ReportRelativePath == "Library/ArtPipeline/Jobs/0123456789abcdef/source-writeback.json",
        "source writeback report is job scoped");
    MeshStandardizationPaths standardizationPaths = paths.GetMeshStandardizationPaths(
        writebackProfile, "0123456789abcdef", new DateTimeOffset(2026, 8, 25, 12, 34, 56, TimeSpan.Zero));
    Check(standardizationPaths.BackupRelativePath.StartsWith(
            "Blender/Backups/ArtPipeline/", StringComparison.Ordinal),
        "mesh standardization backup is repository scoped");
    Check(standardizationPaths.ReportRelativePath ==
          "Library/ArtPipeline/Jobs/0123456789abcdef/mesh-standardization.json",
        "mesh standardization report is job scoped");
    Check(standardizationPaths.ObjectListRelativePath ==
          "Library/ArtPipeline/Jobs/0123456789abcdef/mesh-standardization-objects.json",
        "mesh standardization object list is job scoped");
    Console.WriteLine($"ART_PIPELINE_SELF_TESTS_PASS={passed}");
}
