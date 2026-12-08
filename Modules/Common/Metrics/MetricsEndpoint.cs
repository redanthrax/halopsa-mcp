using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HaloPsaMcp.Modules.Authentication.Services;

namespace HaloPsaMcp.Modules.Common.Metrics;

/// <summary>
/// Gated Prometheus-style metrics endpoint. Enable with MCP_METRICS_ENABLED=1.
/// Requires a bearer matching MCP_METRICS_TOKEN.
/// </summary>
internal static class MetricsEndpoint {
    public static void MapMetrics(this WebApplication app, DateTime startedAt) {
        if (!string.Equals(Environment.GetEnvironmentVariable("MCP_METRICS_ENABLED"), "1", StringComparison.Ordinal)) {
            return;
        }
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MCP_METRICS_TOKEN"))) {
            app.Logger.LogWarning("MCP_METRICS_ENABLED=1 without MCP_METRICS_TOKEN: /metrics is not mapped");
            return;
        }

        app.MapGet("/metrics", async (
            ITokenStore tokens,
            IOAuthFlowStore oauth,
            ClientRegistrationStore clients,
            HttpContext http) => {
            if (!IsAuthorized(http)) {
                return Results.Unauthorized();
            }

            var uptime = (long)(DateTime.UtcNow - startedAt).TotalSeconds;
            var sb = new StringBuilder(512);
            AppendGauge(sb, "halopsa_mcp_uptime_seconds", uptime);
            AppendGauge(sb, "halopsa_mcp_sessions_total", await tokens.GetSessionCountAsync(http.RequestAborted).ConfigureAwait(false));
            AppendGauge(sb, "halopsa_mcp_sessions_active", await tokens.GetActiveSessionCountAsync(http.RequestAborted).ConfigureAwait(false));
            AppendGauge(sb, "halopsa_mcp_oauth_pending", oauth.PendingCount);
            AppendGauge(sb, "halopsa_mcp_oauth_completed", oauth.CompletedCount);
            AppendGauge(sb, "halopsa_mcp_dcr_clients", clients.Count);
            return Results.Text(sb.ToString(), "text/plain; version=0.0.4; charset=utf-8");
        });
    }

    internal static bool IsAuthorized(HttpContext http) {
        var required = Environment.GetEnvironmentVariable("MCP_METRICS_TOKEN");
        if (string.IsNullOrWhiteSpace(required)) {
            return false;
        }
        var auth = http.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(auth["Bearer ".Length..])),
                SHA256.HashData(Encoding.UTF8.GetBytes(required)));
    }

    private static void AppendGauge(StringBuilder sb, string name, long value) {
        sb.Append("# TYPE ").Append(name).AppendLine(" gauge");
        sb.Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).AppendLine();
    }
}
