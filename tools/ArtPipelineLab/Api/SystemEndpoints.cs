using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public static class SystemEndpoints
{
    public static void MapSystemEndpoints(this WebApplication app, JsonSerializerOptions json)
    {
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

        app.MapPost("/api/system/restart", (PipelineJobService jobs, AiRepairService ai, HttpContext context) =>
        {
            if (!EndpointSecurity.IsLocalAiRequest(context)) return Results.StatusCode(403);
            jobs.ResetWorkbenchSession();
            ai.ResetWorkbenchSession();
            // A process respawn is unreliable for desktop-launched sessions;
            // the supported restart contract is a fresh session with no jobs or AI requests.
            return Results.Ok(new { restarted = true, cleared = true, mode = "in-process-reset" });
        });

        app.MapPost("/api/asset-library/register", async (PipelineJobService jobs, HttpContext context) =>
        {
            try
            {
                await jobs.RegisterAssetLibraryAsync(context.RequestAborted);
                return Results.Ok(new { registered = true, name = "SimDM" });
            }
            catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
        });
    }

}
