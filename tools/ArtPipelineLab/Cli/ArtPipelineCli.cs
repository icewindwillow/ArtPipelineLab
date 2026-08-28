using System.Net.Http.Json;
using System.Text.Json;

namespace SimDM.ArtPipelineLab;

/// <summary>
/// Localhost-only CLI client for jobs that do not need artistic judgement. It never writes the
/// source blend, accepts material warnings, approves Join groups, or chooses ambiguous library
/// matches. Any real review gate remains in the web UI.
/// </summary>
internal static class ArtPipelineCli
{
    private static readonly HashSet<JobState> Terminal = new()
    {
        JobState.Completed, JobState.Failed, JobState.Cancelled,
    };

    public static async Task<int> RunSafeAutoAsync(string[] args, JsonSerializerOptions json)
    {
        string? profileId = ValueAfter(args, "--profile");
        if (string.IsNullOrWhiteSpace(profileId))
        {
            Console.Error.WriteLine("用法：--cli-auto --profile <profileId> [--url http://127.0.0.1:5182] " +
                                    "[--skip-reference-render] [--new-job]");
            return 2;
        }

        string baseUrl = ValueAfter(args, "--url") ?? "http://127.0.0.1:5182";
        bool captureReference = !args.Contains("--skip-reference-render", StringComparer.OrdinalIgnoreCase);
        bool newJob = args.Contains("--new-job", StringComparer.OrdinalIgnoreCase);
        using var client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(30) };

        try
        {
            PipelineJob? job = newJob ? null : await FindResumableJob(client, profileId, json);
            if (job == null)
            {
                using HttpResponseMessage response = await client.PostAsJsonAsync("/api/jobs/audit",
                    new AuditRequest { ProfileId = profileId, CaptureReferenceRender = captureReference }, json);
                job = await ReadJob(response, json);
                Console.WriteLine($"ART_PIPELINE_CLI_JOB={job.Id}");
            }
            else Console.WriteLine($"ART_PIPELINE_CLI_RESUMED={job.Id}:{job.State}");

            string previous = "";
            DateTime deadline = DateTime.UtcNow.AddHours(4);
            while (!Terminal.Contains(job.State))
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("等待 Art Pipeline 任务超时。");
                if (job.Stage != previous)
                {
                    previous = job.Stage;
                    Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {job.State}: {job.Stage}");
                }

                if (job.State == JobState.AwaitingApproval)
                {
                    DecisionManifest decision = await BuildSafeDecision(client, job, json);
                    using HttpResponseMessage approve = await client.PostAsJsonAsync(
                        $"/api/jobs/{job.Id}/approve", decision, json);
                    job = await ReadJob(approve, json);
                    Console.WriteLine("ART_PIPELINE_CLI_SAFE_APPROVAL=passed");
                    continue;
                }
                if (job.State == JobState.Approved)
                {
                    using HttpResponseMessage run = await client.PostAsync($"/api/jobs/{job.Id}/run", null);
                    job = await ReadJob(run, json);
                    continue;
                }

                await Task.Delay(750);
                job = await GetJob(client, job.Id, json);
            }

            if (job.State == JobState.Completed)
            {
                Console.WriteLine($"ART_PIPELINE_CLI_COMPLETED={job.Id}");
                return 0;
            }
            Console.Error.WriteLine($"ART_PIPELINE_CLI_{job.State.ToString().ToUpperInvariant()}={job.Error ?? job.Stage}");
            return 1;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("ART_PIPELINE_CLI_BLOCKED=" + error.Message);
            return 1;
        }
    }

    private static async Task<DecisionManifest> BuildSafeDecision(
        HttpClient client, PipelineJob job, JsonSerializerOptions json)
    {
        using JsonDocument audit = await GetJson(client, $"/api/jobs/{job.Id}/audit");
        JsonElement root = audit.RootElement;
        string[] fatal = Strings(root, "fatalIssues");
        string[] warnings = Strings(root, "materialWarnings");
        string[] deletionImpacts = ArrayLength(root, "deletedReferenceImpacts") > 0
            ? new[] { "审计包含删除/引用影响，必须在网页中检查。" }
            : Array.Empty<string>();
        if (fatal.Length + warnings.Length + deletionImpacts.Length > 0)
        {
            string detail = string.Join(" | ", fatal.Concat(warnings).Concat(deletionImpacts));
            throw new InvalidOperationException("安全自动审批拒绝：" + detail);
        }

        // A unique exact library candidate is deterministic. Ambiguous candidates, low-confidence
        // groups and authored Join groups are deliberately left untouched.
        var library = new List<string>();
        if (root.TryGetProperty("libraryDuplicateGroups", out JsonElement groups))
        {
            foreach (JsonElement group in groups.EnumerateArray())
            {
                bool unique = group.TryGetProperty("uniqueCandidate", out JsonElement uniqueProperty)
                    ? uniqueProperty.GetBoolean()
                    : group.TryGetProperty("candidates", out JsonElement candidates) && candidates.GetArrayLength() == 1;
                if (unique && group.TryGetProperty("id", out JsonElement id) && !string.IsNullOrWhiteSpace(id.GetString()))
                    library.Add(id.GetString()!);
            }
        }

        int localMaterialGroups = ArrayLength(root, "exactMaterialDuplicateGroups");
        int libraryMaterialGroups = ArrayLength(root, "libraryMaterialDuplicateGroups");
        if (localMaterialGroups + libraryMaterialGroups > 0)
            Console.WriteLine(
                $"ART_PIPELINE_CLI_AUTO_MATERIAL_REUSE=local:{localMaterialGroups},library:{libraryMaterialGroups}");

        return new DecisionManifest
        {
            SourceSha256 = job.SourceSha256,
            ProfileSha256 = job.ProfileSha256,
            ApprovedLibraryDuplicateGroups = library,
            AcceptMaterialWarnings = false,
            WriteBackSource = false,
        };
    }

    private static async Task<PipelineJob?> FindResumableJob(
        HttpClient client, string profileId, JsonSerializerOptions json)
    {
        using HttpResponseMessage response = await client.GetAsync("/api/jobs");
        response.EnsureSuccessStatusCode();
        PipelineJob[] jobs = await response.Content.ReadFromJsonAsync<PipelineJob[]>(json) ?? Array.Empty<PipelineJob>();
        return jobs.FirstOrDefault(job => string.Equals(job.ProfileId, profileId, StringComparison.Ordinal) &&
                                         !Terminal.Contains(job.State));
    }

    private static async Task<PipelineJob> GetJob(HttpClient client, string id, JsonSerializerOptions json)
    {
        using HttpResponseMessage response = await client.GetAsync($"/api/jobs/{id}");
        return await ReadJob(response, json);
    }

    private static async Task<PipelineJob> ReadJob(HttpResponseMessage response, JsonSerializerOptions json)
    {
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"Art Pipeline API {response.StatusCode}: {body}");
        }
        return await response.Content.ReadFromJsonAsync<PipelineJob>(json)
               ?? throw new InvalidOperationException("Art Pipeline API 未返回任务。");
    }

    private static async Task<JsonDocument> GetJson(HttpClient client, string path)
    {
        using HttpResponseMessage response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        await using Stream stream = await response.Content.ReadAsStreamAsync();
        return await JsonDocument.ParseAsync(stream);
    }

    private static string[] Strings(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? ""
            : item.ToString()).Where(item => item.Length > 0).ToArray();
    }

    private static int ArrayLength(JsonElement root, string property) =>
        root.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.Array
            ? value.GetArrayLength()
            : 0;

    private static string? ValueAfter(string[] args, string option)
    {
        int index = Array.FindIndex(args, item => string.Equals(item, option, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
