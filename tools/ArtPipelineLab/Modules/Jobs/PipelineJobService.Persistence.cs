using System.Text.Json;

namespace SimDM.ArtPipelineLab;

public sealed partial class PipelineJobService
{
    // Keep review/output links usable across a web-service update. Never resume
    // an interrupted conversion or carry an approval into a new process.
    private void RestoreSavedJobs()
    {
        foreach (string path in Directory.EnumerateFiles(_paths.JobsRoot, "job-state.json", SearchOption.AllDirectories))
        {
            try
            {
                PipelineJob? job = JsonSerializer.Deserialize<PipelineJob>(File.ReadAllText(path), _json);
                if (job is null || !Guid.TryParseExact(job.Id, "N", out _) ||
                    Path.GetFullPath(Path.GetDirectoryName(path)!) != Path.GetFullPath(JobDirectory(job))) continue;
                if (job.State is not (JobState.Completed or JobState.Failed or JobState.Cancelled or JobState.AwaitingApproval))
                {
                    job.State = JobState.Cancelled;
                    job.Stage = "服务已重启，请重新检查并确认；不会自动继续转换。";
                }
                _jobs.TryAdd(job.Id, job);
            }
            catch (Exception error) when (error is IOException or JsonException or ArgumentException)
            { Console.Error.WriteLine("Cannot restore pipeline job: " + error.Message); }
        }
    }

    private void PersistJob(PipelineJob job)
    {
        try { lock (job.Logs) WriteJsonAtomic(Path.Combine(JobDirectory(job), "job-state.json"), job); }
        catch (IOException error) { Console.Error.WriteLine("Cannot save pipeline job state: " + error.Message); }
    }
}
