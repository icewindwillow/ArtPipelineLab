using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public static class ProfileEndpoints
{
    public static void MapProfileEndpoints(this WebApplication app, JsonSerializerOptions json)
    {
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
                            sourceWritebackAutomatic = profile.SourceWriteback.Automatic,
                            lightmapper = profile.Render.Lightmapper,
                            portableLightingEnabled = profile.Render.PortableLighting.Enabled,
                            separatePortableBake = profile.Render.ExteriorFill.SeparatePortableBake,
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
                        return new { id, PackId = "", DisplayName = id, SourceBlend = "", sourceWritebackEnabled = false, sourceWritebackAutomatic = false,
                            lightmapper = "", portableLightingEnabled = false, separatePortableBake = false, portableLightingMode = "",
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

        app.MapGet("/api/profiles/{id}/settings", (string id, PipelineJobService jobs) =>
        {
            try { return Results.Json(jobs.GetProfileSettings(id), json); }
            catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
        });
        app.MapPut("/api/profiles/{id}/settings", (string id, ProfileSettingsRequest request, HttpContext http, PipelineJobService jobs) =>
        {
            if (!EndpointSecurity.IsLocalAiRequest(http)) return Results.StatusCode(403);
            try { return Results.Json(jobs.SaveProfileSettings(id, request), json); }
            catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
        });

        app.MapPost("/api/profiles/{id}/edgar-plan", async (string id, EdgarPlanRequest request, HttpContext http, PipelineJobService jobs) =>
        {
            if (!EndpointSecurity.IsLocalAiRequest(http)) return Results.StatusCode(403);
            try { return Results.Json(await jobs.PlanEdgarAsync(id, request, http.RequestAborted), json); }
            catch (OperationCanceledException) { return Results.BadRequest(new { error = "自动识别超时或已取消，未修改源文件。" }); }
            catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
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
    }
}
