using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public static class JobEndpoints
{
    public static void MapJobEndpoints(this WebApplication app, JsonSerializerOptions json)
    {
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
    }
}
