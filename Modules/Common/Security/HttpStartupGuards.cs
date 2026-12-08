using HaloPsaMcp.Modules.Authentication.Services;

namespace HaloPsaMcp.Modules.Common.Security;

/// <summary>Fail-closed checks before starting HTTP / production mode.</summary>
internal static class HttpStartupGuards {
    internal const string AllowAnyRedirectEnv = "MCP_DCR_ALLOW_ANY_REDIRECT";

    internal static void EnsureHttpModeSecurity() {
        if (OAuthDiscovery.RequiresDcrInitialAccessToken()) {
            return;
        }

        var allowlist = DcrRedirectUriAllowlist.Resolve();
        if (allowlist.Enabled && allowlist.AllowedUris.Count > 0) {
            return;
        }

        if (IsTruthy(Environment.GetEnvironmentVariable(AllowAnyRedirectEnv))) {
            return;
        }

        throw new InvalidOperationException(
            "Refusing to start in HTTP mode with open client registration and no redirect URI allowlist: " +
            "anyone could register a client that receives users' authorization codes. Set " +
            "MCP_DCR_ALLOWED_REDIRECT_URIS (e.g. the Claude callbacks), or MCP_DCR_INITIAL_ACCESS_TOKEN without " +
            $"MCP_ALLOW_OPEN_DCR=1. {AllowAnyRedirectEnv}=1 skips this check (local testing only).");
    }

    internal static bool StdioOAuthBindAllInterfaces() =>
        IsTruthy(Environment.GetEnvironmentVariable("HTTP_BIND_ALL"));

    internal static bool IsTruthy(string? value) =>
        value is "1" or "true" or "yes" or "on";
}
