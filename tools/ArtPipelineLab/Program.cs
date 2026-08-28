using System.Text.Json;
using System.Text.Json.Serialization;
using SimDM.ArtPipelineLab;

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
};
json.Converters.Add(new JsonStringEnumConverter());

if (args.Contains("--cli-auto", StringComparer.OrdinalIgnoreCase))
{
    Environment.ExitCode = await ArtPipelineCli.RunSafeAutoAsync(args, json);
    return;
}

if (args.Contains("--self-test", StringComparer.OrdinalIgnoreCase))
{
    BackendSelfTests.Run(json);
    return;
}

if (args.Contains("--ai-self-test", StringComparer.OrdinalIgnoreCase))
{
    await AiRepairTests.RunLiveAsync();
    return;
}

// Published builds and framework-dependent builds have different output depths.
// Walk upward so the web UI is found in either layout instead of serving API-only 404s.
string toolRoot = ToolRootLocator.FindToolRoot();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = toolRoot,
    WebRootPath = Path.Combine(toolRoot, "wwwroot"),
});
builder.Services.AddSingleton(json);
builder.Services.AddSingleton<PipelinePaths>();
builder.Services.AddSingleton<ProcessRunner>();
builder.Services.AddSingleton<BlenderPipelineClient>();
builder.Services.AddSingleton<UnityPipelineClient>();
builder.Services.AddSingleton<PipelineJobService>();
builder.Services.AddSingleton<BlenderSessionService>();
builder.Services.AddSingleton<IAiRepairClient, CodexRepairClient>();
builder.Services.AddSingleton<AiRepairService>();
var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapProfileEndpoints(json);
app.MapJobEndpoints(json);
app.MapArtifactEndpoints(json);
app.MapAiEndpoints(json);
app.MapSystemEndpoints(json);

app.Urls.Add(Environment.GetEnvironmentVariable("ART_PIPELINE_LAB_URL") ?? "http://127.0.0.1:5182");
Console.WriteLine("Art Pipeline Lab: " + string.Join(", ", app.Urls));
await app.RunAsync();
