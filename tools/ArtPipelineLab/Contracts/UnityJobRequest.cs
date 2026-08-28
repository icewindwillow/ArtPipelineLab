using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public sealed class UnityJobRequest
{
    public string JobId { get; set; } = "";
    public string ProjectRoot { get; set; } = "";
    public string ProfilePath { get; set; } = "";
    public string HandoffPath { get; set; } = "";
    public string ResultPath { get; set; } = "";
    public string StatusPath { get; set; } = "";
}
