using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public static class ArtifactEndpoints
{
    public static void MapArtifactEndpoints(this WebApplication app, JsonSerializerOptions json)
    {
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
    }
}
