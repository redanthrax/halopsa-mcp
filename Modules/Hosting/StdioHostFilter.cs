using HaloPsaMcp.Modules.Common.Models;

namespace HaloPsaMcp.Modules.Hosting;

/// <summary>Refuses stdio sign-in listener requests addressed to a host name that isn't this machine or AUTH_BASE_URL.</summary>
internal static class StdioHostFilter {
    private static readonly HashSet<string> LoopbackHosts =
        new(["localhost", "127.0.0.1", "[::1]", "::1"], StringComparer.OrdinalIgnoreCase);

    internal static bool IsAllowed(string host, AppConfig config) {
        if (LoopbackHosts.Contains(host)) {
            return true;
        }

        return MatchesHost(host, AppConfigRuntime.ResolveAuthBaseUrl(config))
            || MatchesHost(host, AppConfigRuntime.ResolvePublicBaseUrl(config));
    }

    internal static Task InvokeAsync(HttpContext context, RequestDelegate next, AppConfig config) {
        if (IsAllowed(context.Request.Host.Host, config)) {
            return next(context);
        }

        context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
        return Task.CompletedTask;
    }

    private static bool MatchesHost(string host, string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
        && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase);
}
