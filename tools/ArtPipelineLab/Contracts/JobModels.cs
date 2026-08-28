using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public sealed class AuditRequest
{
    public string ProfileId { get; set; } = "";
    public bool CaptureReferenceRender { get; set; }
}

public sealed class MeshCountContractSyncRequest
{
    public string SourceSha256 { get; set; } = "";
    public string ProfileSha256 { get; set; } = "";
    public List<string> AssetIds { get; set; } = new();
    public List<string> RemoveEmptyAssetIds { get; set; } = new();
}

public sealed class MeshGroupStandardizationRequest
{
    public string SourceSha256 { get; set; } = "";
    public string ProfileSha256 { get; set; } = "";
    public List<string> GroupIds { get; set; } = new();
}

public sealed class DecisionManifest
{
    public int SchemaVersion { get; set; } = PipelineSchema.CurrentVersion;
    public string SourceSha256 { get; set; } = "";
    public string ProfileSha256 { get; set; } = "";
    public List<string> ApprovedExactDuplicateGroups { get; set; } = new();
    public List<string> ApprovedAssetDuplicateGroups { get; set; } = new();
    public List<string> ApprovedLibraryDuplicateGroups { get; set; } = new();
    public List<string> ApprovedJoinGroups { get; set; } = new();
    public Dictionary<string, string> ExportOwnershipChoices { get; set; } = new();
    public bool AcceptMaterialWarnings { get; set; }
    public bool WriteBackSource { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum JobState
{
    Queued,
    Auditing,
    AwaitingApproval,
    Approved,
    ProcessingBlender,
    WaitingForUnity,
    ProcessingUnity,
    Completed,
    Failed,
    Cancelled
}

public sealed class PipelineJob
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ProfileId { get; init; } = "";
    public bool CaptureReferenceRender { get; init; }
    public JobState State { get; set; } = JobState.Queued;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string Stage { get; set; } = "排队";
    public string? Error { get; set; }
    public string? AuditPath { get; set; }
    public string? DecisionPath { get; set; }
    public string? HandoffPath { get; set; }
    public string? UnityResultPath { get; set; }
    public bool WriteBackSource { get; set; }
    public string? SourceBackupPath { get; set; }
    public string? SourceWritebackReportPath { get; set; }
    public string? SourceSha256AfterWriteback { get; set; }
    public string SourceSha256 { get; set; } = "";
    public string ProfileSha256 { get; set; } = "";
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public List<string> Logs { get; } = new();

    [JsonIgnore]
    public CancellationTokenSource Cancellation { get; } = new();
}

public record SourceWritebackPaths(string BackupRelativePath, string ReportRelativePath);
public record MeshStandardizationPaths(
    string BackupRelativePath, string ReportRelativePath, string ObjectListRelativePath);

