using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public static class AiEndpoints
{
    public static void MapAiEndpoints(this WebApplication app, JsonSerializerOptions json)
    {
        app.MapGet("/api/jobs/{id}/ai-context", (string id, AiRepairService ai) =>
        {
            try {
                var context = ai.GetContext(id);
                return Results.Json(new { available = CodexRepairClient.FindCodex() is not null,
                    provider = "ChatGPT / Codex CLI", context.ContextHash, context.Payload }, json);
            }
            catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
        });

        app.MapPost("/api/jobs/{id}/ai-review", (string id, AiRepairRequest request, HttpContext http, AiRepairService ai) =>
        {
            if (!EndpointSecurity.IsLocalAiRequest(http)) return Results.StatusCode(403);
            try { return Results.Json(ai.Start(id, request), json, statusCode: 202); }
            catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
        });

        app.MapGet("/api/ai-reviews/{id}", (string id, AiRepairService ai) =>
        {
            try { return Results.Json(ai.Get(id), json); }
            catch (KeyNotFoundException error) { return Results.NotFound(new { error = error.Message }); }
        });

        app.MapPost("/api/ai-reviews/{id}/apply", (string id, AiApplyRequest request, HttpContext http, AiRepairService ai) =>
        {
            if (!EndpointSecurity.IsLocalAiRequest(http)) return Results.StatusCode(403);
            try { return Results.Json(ai.Apply(id, request), json, statusCode: 202); }
            catch (Exception error) { return Results.BadRequest(new { error = error.Message }); }
        });
    }
}
