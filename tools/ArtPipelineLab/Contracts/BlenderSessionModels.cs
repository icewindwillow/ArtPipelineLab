namespace SimDM.ArtPipelineLab;

public sealed class BlenderSessionDiscoveryResponse
{
    public List<BlenderSessionCandidate> Sessions { get; set; } = new();
    public List<BlenderSessionCandidate> RepositoryCandidates { get; set; } = new();
    public string Warning { get; set; } = "";
    public string Diagnostic { get; set; } = "";
}

public sealed class BlenderSessionCandidate
{
    public string ProcessId { get; set; } = "";
    public string WindowTitle { get; set; } = "";
    public string FileName { get; set; } = "";
    public string SourceBlend { get; set; } = "";
    public bool Eligible { get; set; }
    public string ExistingProfileId { get; set; } = "";
    public string Status { get; set; } = "";
}

public sealed class ProfileBootstrapRequest
{
    public string SourceBlend { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string PackId { get; set; } = "";
    public string DisplayName { get; set; } = "";
}

public sealed class ProfileBootstrapResponse
{
    public string ProfileId { get; set; } = "";
    public string SourceBlend { get; set; } = "";
    public string PackId { get; set; } = "";
    public string Message { get; set; } = "";
}
