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
Console.WriteLine("[Startup] 正在定位工作台资源…");
string toolRoot = ToolRootLocator.FindToolRoot();
Console.WriteLine("[Startup] 工作台资源：" + toolRoot);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = toolRoot,
    WebRootPath = Path.Combine(toolRoot, "wwwroot"),
});
Console.WriteLine("[Startup] ASP.NET Host 已创建");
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
Console.WriteLine("[Startup] 服务容器已构建");
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        // This is a localhost control surface, not a CDN.  Keeping an old
        // index/app script can strand the power button in a disabled state
        // after a frontend fix, so always revalidate UI resources.
        string extension = Path.GetExtension(context.File.Name);
        if (extension is ".html" or ".js" or ".css")
        {
            context.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            context.Context.Response.Headers.Pragma = "no-cache";
            context.Context.Response.Headers.Expires = "0";
        }
    },
});

app.MapProfileEndpoints(json);
app.MapJobEndpoints(json);
app.MapArtifactEndpoints(json);
app.MapAiEndpoints(json);
app.MapSystemEndpoints(json);

app.Urls.Add(Environment.GetEnvironmentVariable("ART_PIPELINE_LAB_URL") ?? "http://127.0.0.1:5182");
Console.WriteLine("Art Pipeline Lab: " + string.Join(", ", app.Urls));
await app.RunAsync();
