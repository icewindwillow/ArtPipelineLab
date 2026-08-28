using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public static class EndpointSecurity
{
    public static bool IsLocalAiRequest(HttpContext http)
    {
        // Prevent another website or DNS rebinding from spending the local user's
        // model quota or applying a repair. No permissive CORS is enabled.
        if (http.Connection.RemoteIpAddress is not { } ip || !System.Net.IPAddress.IsLoopback(ip)) return false;
        if (http.Request.Host.Host is not ("127.0.0.1" or "localhost" or "::1" or "[::1]")) return false;
        string origin = http.Request.Headers.Origin.ToString();
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            uri.GetLeftPart(UriPartial.Authority) == $"{http.Request.Scheme}://{http.Request.Host}";
    }

}
