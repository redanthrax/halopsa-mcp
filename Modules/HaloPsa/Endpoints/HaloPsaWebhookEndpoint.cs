using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Patterns;
using HaloPsaMcp.Modules.Triggers;

namespace HaloPsaMcp.Modules.HaloPsa.Endpoints;

/// <summary>
/// Receives HaloPSA webhooks (Basic authentication) and evicts the cached reads they affect, so
/// changes made in HaloPSA itself don't wait for a cache TTL.
/// </summary>
internal static class HaloPsaWebhookEndpoint {
    internal const string WebhookSecretEnv = "HALOPSA_WEBHOOK_SECRET";
    internal const string UsernameEnv = "HALOPSA_WEBHOOK_USERNAME";
    internal const string DefaultUsername = "halopsa-mcp";
    internal const string RateLimitPolicy = "halopsa-webhook";
    private const int MaxBodyBytes = 64 * 1024;
    internal const int MaxItemsPerDelivery = 50;

    internal static bool IsEnabled => SecretEnv.IsSet(WebhookSecretEnv);

    internal static void MapHaloPsaWebhook(this IEndpointRouteBuilder app) {
        if (!IsEnabled) {
            return;
        }
        app.MapPost("/webhooks/halopsa", HandleAsync)
            .RequireRateLimiting(RateLimitPolicy)
            .DisableAntiforgery();
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http, HaloPsaReadCache cache, HaloPsaConfig config, ILoggerFactory loggerFactory,
        IEventInbox inbox, EventInboxMetrics metrics, McpToolsets toolsets, Workflow.WorkflowOptions workflow,
        IMcpResourceNotifier resourceNotifier, TriggerEventRouter triggerRouter, TriggerOptions triggerOptions,
        PatternEventRouter patternRouter) {
        var logger = loggerFactory.CreateLogger(typeof(HaloPsaWebhookEndpoint));
        if (!IsAuthorized(http.Request.Headers.Authorization.ToString())) {
            logger.LogWarning("HaloPSA webhook rejected — bad credentials | ip={Ip}",
                LogValue.Clean(http.Connection.RemoteIpAddress?.ToString()));
            return Results.Unauthorized();
        }
        if (http.Request.ContentLength > MaxBodyBytes) {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var body = await ReadBodyAsync(http.Request, http.RequestAborted).ConfigureAwait(false);
        if (body is null) {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var tenant = HaloPsaReadCache.TenantKey(config);
        if (ItemCount(body) > MaxItemsPerDelivery) {
            // Still 204: an error would make HaloPSA retry the same batch every few seconds.
            await cache.InvalidateAfterUntypedWriteAsync(tenant, sessionId: null, http.RequestAborted).ConfigureAwait(false);
            logger.LogWarning("HaloPSA webhook over {Max} items — evicted tenant-wide, inbox skipped | ip={Ip}",
                MaxItemsPerDelivery, LogValue.Clean(http.Connection.RemoteIpAddress?.ToString()));
            return Results.NoContent();
        }
        var (records, tenantWide) = await EvictAsync(cache, tenant, body, http.RequestAborted).ConfigureAwait(false);
        logger.LogInformation("HaloPSA webhook | records={Records} tenantWide={TenantWide}",
            records.Count == 0 ? "none" : string.Join(",", records), tenantWide);
        var deliveries = EventInboxDeliveries.Parse(body);
        if (toolsets.EnabledToolsets.Contains(McpToolsets.Events) || workflow.Enabled || workflow.ProposalsEnabled || triggerOptions.Enabled) {
            await AppendToInboxAsync(inbox, metrics, logger, tenant, deliveries, http.RequestAborted).ConfigureAwait(false);
        }
        await NotifyResourcesAsync(resourceNotifier, deliveries, toolsets, http.RequestAborted).ConfigureAwait(false);
        await triggerRouter.RouteAsync(tenant, deliveries, http.RequestAborted).ConfigureAwait(false);
        patternRouter.EnqueueDeliveries(deliveries);
        return Results.NoContent();
    }

    internal static Task AppendToInboxAsync(
        IEventInbox inbox, EventInboxMetrics metrics, ILogger logger, string tenant, byte[] body, CancellationToken cancellationToken) =>
        AppendToInboxAsync(inbox, metrics, logger, tenant, EventInboxDeliveries.Parse(body), cancellationToken);

    private static async Task AppendToInboxAsync(
        IEventInbox inbox, EventInboxMetrics metrics, ILogger logger, string tenant, List<InboxDelivery> deliveries,
        CancellationToken cancellationToken) {
        if (deliveries.Count == 0) {
            return;
        }
        try {
            var result = await inbox.AppendAsync(tenant, deliveries, cancellationToken).ConfigureAwait(false);
            metrics.Record(result);
            logger.EventsAppended(result.Added, result.Deduped, result.Trimmed);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            // The delivery already evicted the cache; failing it would only make HaloPSA retry the eviction.
            metrics.Failure();
            logger.EventAppendFailed(ex.GetType().Name);
        }
    }

    private static Task NotifyResourcesAsync(
        IMcpResourceNotifier notifier, List<InboxDelivery> deliveries, McpToolsets toolsets, CancellationToken cancellationToken) {
        if (deliveries.Count == 0) {
            return Task.CompletedTask;
        }
        var uris = new List<string>();
        if (toolsets.EnabledToolsets.Contains(McpToolsets.Events)) {
            uris.Add(HaloPsaMcpResources.EventsInboxUri);
        }
        foreach (var d in deliveries) {
            if (d.RecordId is { } id and > 0) {
                switch (d.RecordType) {
                    case "ticket":
                        uris.Add(HaloPsaMcpResources.TicketUri(id));
                        break;
                    case "client":
                        uris.Add(HaloPsaMcpResources.ClientUri(id));
                        break;
                    case "asset":
                        uris.Add(HaloPsaMcpResources.AssetUri(id));
                        break;
                }
            }
            uris.AddRange(d.RelatedTicketIds.Where(t => t > 0).Select(HaloPsaMcpResources.TicketUri));
        }
        return uris.Count == 0 ? Task.CompletedTask : notifier.NotifyUpdatedAsync(uris, cancellationToken);
    }

    internal static async Task<(List<WebhookRecord> Records, bool TenantWide)> EvictAsync(
        HaloPsaReadCache cache, string tenant, byte[] body, CancellationToken cancellationToken) {
        var records = HaloPsaWebhookEvents.Parse(body);
        var tags = records.Select(r => r.Tags).OfType<IReadOnlyList<string>>().SelectMany(t => t).Distinct(StringComparer.Ordinal).ToList();
        var tenantWide = records.Count == 0 || records.Any(r => r.Tags is null);
        if (tags.Count > 0) {
            await cache.InvalidateAsync(tenant, tags, cancellationToken).ConfigureAwait(false);
        }
        if (tenantWide) {
            await cache.InvalidateAfterUntypedWriteAsync(tenant, sessionId: null, cancellationToken).ConfigureAwait(false);
        }
        return (records, tenantWide);
    }

    internal static bool IsAuthorized(string authorization) {
        var secret = SecretEnv.Get(WebhookSecretEnv);
        if (string.IsNullOrEmpty(secret) ||
            !AuthenticationHeaderValue.TryParse(authorization, out var header) ||
            !string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(header.Parameter)) {
            return false;
        }
        string decoded;
        try {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter));
        } catch (FormatException) {
            return false;
        }
        var separator = decoded.IndexOf(':', StringComparison.Ordinal);
        if (separator < 0) {
            return false;
        }
        var username = Environment.GetEnvironmentVariable(UsernameEnv) is { Length: > 0 } u ? u : DefaultUsername;
        var userMatches = SameSecret(decoded[..separator], username);
        var secretMatches = SameSecret(decoded[(separator + 1)..], secret);
        return userMatches && secretMatches;
    }

    internal static int ItemCount(byte[] body) {
        try {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 1;
        } catch (JsonException) {
            return 1;
        }
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken) {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0) {
            if (buffer.Length + read > MaxBodyBytes) {
                return null;
            }
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return buffer.ToArray();
    }

    private static bool SameSecret(string presented, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}
