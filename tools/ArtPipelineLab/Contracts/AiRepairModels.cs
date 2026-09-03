using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimDM.ArtPipelineLab;

public record AiMaterialCandidate(string Id, string ClassName, string SourceProfileId, JsonObject Settings);
public record AiProfileAssetCandidate(string Id, JsonObject Asset);
public record AiRepairContext(string JobId, string ProfileId, string SourceSha256, string ProfileSha256,
    string ContextHash, JsonObject Payload, IReadOnlyList<AiMaterialCandidate> Candidates,
    IReadOnlyList<AiProfileAssetCandidate>? ProfileCandidates = null);
public record AiRepairRequest(string ContextHash, bool ConsentToSend);
public record AiApplyRequest(bool Confirmed);
public record AiRepairAnswer(string Summary, string[] CandidateIds, string[] ManualSteps,
    string[]? ProfileAssetIds = null);
public record AiRepairReview(string Id, string JobId, string State, string Summary,
    IReadOnlyList<AiMaterialCandidate> Fixes, string[] ManualSteps, string? Error = null,
    string? ReplacementJobId = null,
    IReadOnlyList<AiProfileAssetCandidate>? ProfileFixes = null);
