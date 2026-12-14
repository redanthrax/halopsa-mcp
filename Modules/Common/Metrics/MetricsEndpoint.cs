using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.Patterns;
using HaloPsaMcp.Modules.Triggers;
using HaloPsaMcp.Modules.Workflow;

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
            HaloPsaReadCache readCache,
            EventInboxMetrics events,
            WorkflowMetrics workflow,
            WorkflowOptions workflowOptions,
            TriggerMetrics triggers,
            TriggerOptions triggerOptions,
            PatternMetrics patterns,
            PatternOptions patternOptions,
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
            if (readCache.IsActive) {
                AppendCacheCounters(sb, readCache.Metrics);
            }
            AppendEventCounters(sb, events);
            if (workflowOptions.Enabled || workflowOptions.ProposalsEnabled) {
                AppendWorkflowCounters(sb, workflow);
            }
            if (triggerOptions.Enabled) {
                AppendTriggerCounters(sb, triggers);
            }
            if (patternOptions.Enabled) {
                AppendPatternCounters(sb, patterns);
            }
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

    internal static void AppendCacheCounters(StringBuilder sb, HaloPsaCacheMetrics metrics) {
        var tiers = Enum.GetValues<HaloPsaCacheTier>();
        AppendLabelledCounter(sb, "halopsa_mcp_cache_hits_total", tiers.Select(t => (TierLabel(t), metrics.Hits(t))));
        AppendLabelledCounter(sb, "halopsa_mcp_cache_misses_total", tiers.Select(t => (TierLabel(t), metrics.Misses(t))));
        AppendCounter(sb, "halopsa_mcp_cache_evictions_total", metrics.Evictions);
        AppendLabelledCounter(sb, "halopsa_mcp_cache_invalidations_total", Enum.GetValues<HaloPsaEvictionScope>()
            .Select(s => ("scope=\"" + s.ToString().ToLowerInvariant() + "\"", metrics.Invalidations(s))));
        AppendCounter(sb, "halopsa_mcp_cache_oversize_total", metrics.Oversize);
        AppendCounter(sb, "halopsa_mcp_cache_bypassed_total", metrics.Bypassed);
    }

    internal static void AppendEventCounters(StringBuilder sb, EventInboxMetrics metrics) {
        AppendCounter(sb, "halopsa_mcp_events_received_total", metrics.Received);
        AppendCounter(sb, "halopsa_mcp_events_deduped_total", metrics.Deduped);
        AppendCounter(sb, "halopsa_mcp_events_trimmed_total", metrics.Trimmed);
        AppendCounter(sb, "halopsa_mcp_events_append_failures_total", metrics.Failed);
    }

    internal static void AppendWorkflowCounters(StringBuilder sb, WorkflowMetrics metrics) {
        foreach (var (name, value) in metrics.Counters()) {
            AppendCounter(sb, name, value);
        }
    }

    internal static void AppendTriggerCounters(StringBuilder sb, TriggerMetrics metrics) {
        foreach (var (name, value) in metrics.Counters()) {
            AppendCounter(sb, name, value);
        }
    }

    internal static void AppendPatternCounters(StringBuilder sb, PatternMetrics metrics) {
        foreach (var (name, value) in metrics.Counters()) {
            AppendCounter(sb, name, value);
        }
    }

    private static string TierLabel(HaloPsaCacheTier tier) => "tier=\"" + tier.ToString().ToLowerInvariant() + "\"";

    private static void AppendCounter(StringBuilder sb, string name, long value) {
        sb.Append("# TYPE ").Append(name).AppendLine(" counter");
        sb.Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).AppendLine();
    }

    private static void AppendLabelledCounter(StringBuilder sb, string name, IEnumerable<(string Labels, long Value)> series) {
        sb.Append("# TYPE ").Append(name).AppendLine(" counter");
        foreach (var (labels, value) in series) {
            sb.Append(name).Append('{').Append(labels).Append("} ")
                .Append(value.ToString(CultureInfo.InvariantCulture)).AppendLine();
        }
    }

    private static void AppendGauge(StringBuilder sb, string name, long value) {
        sb.Append("# TYPE ").Append(name).AppendLine(" gauge");
        sb.Append(name).Append(' ').Append(value.ToString(CultureInfo.InvariantCulture)).AppendLine();
    }
}
