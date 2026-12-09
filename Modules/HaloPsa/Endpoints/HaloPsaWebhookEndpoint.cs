using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Models;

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
    private static readonly string[] TicketIdKeys = ["ticket_id", "faultid", "Faultid"];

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
        HttpContext http, HaloPsaReadCache cache, HaloPsaConfig config, ILoggerFactory loggerFactory) {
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

        var ticketIds = TicketIds(body);
        var tenant = HaloPsaReadCache.TenantKey(config);
        if (ticketIds.Count > 0) {
            await cache.InvalidateAsync(
                tenant, ticketIds.Select(HaloPsaCacheTags.Ticket).Append(HaloPsaCacheTags.Tickets), http.RequestAborted).ConfigureAwait(false);
        } else {
            await cache.InvalidateAfterUntypedWriteAsync(tenant, sessionId: null, http.RequestAborted).ConfigureAwait(false);
        }
        logger.LogInformation("HaloPSA webhook | tickets={Tickets}",
            ticketIds.Count == 0 ? "none (tenant-wide eviction)" : string.Join(",", ticketIds));
        return Results.NoContent();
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

    internal static List<int> TicketIds(byte[] body) {
        var ids = new List<int>();
        try {
            using var doc = JsonDocument.Parse(body);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : [doc.RootElement];
            ids.AddRange(items.Where(i => i.ValueKind == JsonValueKind.Object).Select(TicketId).OfType<int>());
        } catch (JsonException) {
            return [];
        }
        return ids.Distinct().ToList();
    }

    // HaloPSA puts custom-payload fields under "content" and the record id in "object_id".
    private static int? TicketId(JsonElement item) {
        if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object &&
            DirectTicketId(content) is { } fromContent) {
            return fromContent;
        }
        if (DirectTicketId(item) is { } direct) {
            return direct;
        }
        return item.TryGetProperty("event", out var evt) && evt.ValueKind == JsonValueKind.String &&
               TicketEvent(evt.GetString()!) && item.TryGetProperty("object_id", out var objectId)
            ? PositiveInt(objectId)
            : null;
    }

    private static bool TicketEvent(string name) =>
        name.Contains("ticket", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "closed", StringComparison.OrdinalIgnoreCase);

    private static int? DirectTicketId(JsonElement item) {
        foreach (var name in TicketIdKeys) {
            if (item.TryGetProperty(name, out var value)) {
                return PositiveInt(value);
            }
        }
        return null;
    }

    private static int? PositiveInt(JsonElement value) => value.ValueKind switch {
        JsonValueKind.Number when value.TryGetInt32(out var n) && n > 0 => n,
        JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s > 0 => s,
        _ => null
    };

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
