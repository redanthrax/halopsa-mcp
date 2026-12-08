using ModelContextProtocol.AspNetCore;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>
/// Streamable HTTP transport options for production deployments.
/// </summary>
internal static class McpHttpTransportConfiguration {
    private const string StatelessEnv = "MCP_HTTP_STATELESS";
    private const string TokenBackendEnv = "HALOPSA_TOKEN_STORE_BACKEND";

    internal static void Configure(HttpServerTransportOptions options) {
        McpServerSetup.ConfigureHttpSessionInstructions(options);
        options.SessionMode = ResolveSessionMode();
        if (options.SessionMode != HttpServerSessionMode.Stateless && ResolveIdleTimeout() is { } idleTimeout) {
            // The SDK marks every stateful-session option obsolete; this override only applies to pre-2026-07-28 clients.
#pragma warning disable MCP9006
            options.IdleTimeout = idleTimeout;
#pragma warning restore MCP9006
        }
    }

    /// <summary>
    /// Stateless serves every request independently. Otherwise clients using the initialize
    /// handshake get a session and clients on the 2026-07-28 revision or later are served statelessly.
    /// </summary>
    internal static HttpServerSessionMode ResolveSessionMode() =>
        ResolveStateless() ? HttpServerSessionMode.Stateless : HttpServerSessionMode.StatefulForInitializeClients;

    /// <summary>
    /// When true, each POST /mcp is handled independently (no Mcp-Session-Id affinity).
    /// Required for multi-replica deployments where callers (e.g. Claude.ai) do not
    /// stick to one pod.
    /// </summary>
    internal static bool ResolveStateless() {
        var raw = Environment.GetEnvironmentVariable(StatelessEnv);
        if (string.IsNullOrWhiteSpace(raw)) {
            return IsRedisBackend();
        }
        if (raw is "0" or "false" or "no" or "off") {
            return false;
        }
        if (raw is "auto") {
            return IsRedisBackend();
        }
        return raw is "1" or "true" or "yes" or "on";
    }

    internal static bool IsRedisBackend() =>
        string.Equals(
            Environment.GetEnvironmentVariable(TokenBackendEnv),
            "redis",
            StringComparison.OrdinalIgnoreCase);

    private static TimeSpan? ResolveIdleTimeout() {
        var raw = Environment.GetEnvironmentVariable("MCP_HTTP_IDLE_TIMEOUT_MINUTES");
        return int.TryParse(raw, out var minutes) && minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
    }
}
