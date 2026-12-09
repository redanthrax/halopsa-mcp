using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

/// <summary>Checks for, and creates or repairs, the HaloPSA webhook that evicts this server's read cache.</summary>
internal static class CacheWebhookSetup {
    internal const string WebhookName = "HaloPSA MCP cache invalidation";
    internal const string SetupToolName = "halopsa_setup_cache_webhook";

    // HaloPSA event numbers (Configuration > Integrations > Webhooks > Events). Not 61 or 1004: HaloPSA
    // rejects them without criteria or a chosen action, and 19/1032 already cover those changes.
    internal static readonly (int Number, string Name)[] Events = [
        (3, "New Ticket Logged"),
        (19, "Ticket Updated by User"),
        (39, "Closed"),
        (76, "Ticket Status Changed"),
        (1032, "Ticket Updated by Agent"),
        (1072, "Ticket Deleted"),
        (1010, "Client Created"),
        (1011, "Client Updated"),
        (1012, "Client Deleted"),
        (1013, "Site Created"),
        (1014, "Site Updated"),
        (1015, "Site Deleted"),
        (1016, "User Created"),
        (1017, "User Updated"),
        (1018, "User Deleted"),
        (1024, "Asset Created"),
        (1025, "Asset Updated"),
        (1026, "Asset Deleted"),
        (1198, "Ticket Type Created"),
        (1199, "Ticket Type Updated"),
        (1200, "Ticket Type Deleted")
    ];

    internal sealed record Status(string State, string Message, string? NextStep = null, string? WebhookId = null, IReadOnlyList<string>? Problems = null) {
        internal bool CanSetUp => State is "missing" or "needs_update";
    }

    internal static string? WebhookUrl(AppConfig config) {
        var baseUrl = AppConfigRuntime.ResolvePublicBaseUrl(config);
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && !uri.IsLoopback
            ? baseUrl + "/webhooks/halopsa"
            : null;
    }

    internal static async Task<Status> CheckAsync(HaloPsaClient client, AppConfig config, CancellationToken cancellationToken) {
        if (McpRuntime.HostMode != McpHostMode.Http) {
            return new("unavailable", "Desktop stdio mode: HaloPSA can't reach this server, so cache invalidation by webhook doesn't apply.");
        }
        if (!HaloPsaWebhookEndpoint.IsEnabled) {
            return new("unavailable",
                $"The server has no webhook endpoint because {HaloPsaWebhookEndpoint.WebhookSecretEnv} isn't set.",
                $"Set {HaloPsaWebhookEndpoint.WebhookSecretEnv} on the server (Helm: halopsa.webhook.secret) and restart it.");
        }
        var url = WebhookUrl(config);
        if (url is null) {
            return new("unavailable",
                "The server's public URL isn't an https address HaloPSA can reach.",
                "Set HALOPSA_PUBLIC_URL (or AUTH_BASE_URL) to the server's public https URL.");
        }

        JsonElement list;
        try {
            list = await client.GetAsync<JsonElement>("/api/Webhook", cancellationToken: cancellationToken).ConfigureAwait(false);
        } catch (HaloPsaApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) {
            return new("unavailable",
                $"HaloPSA refused the webhook API ({(int)ex.StatusCode!}), so the webhook can't be set up from here.",
                "In HaloPSA, enable the admin:webhooks permission on this server's API application, then sign in again. " +
                "The signed-in agent also needs permission to manage webhooks. Otherwise an admin can create it by hand (see README, Caching).");
        }

        var match = Find(list, url);
        if (match is null) {
            return new("missing", "The cache webhook isn't set up, so changes made in HaloPSA wait for cache TTLs.",
                $"Call {SetupToolName} to preview it, then with confirm=true to create it.");
        }

        var id = match.Value.GetProperty("id").GetString();
        var detail = await client.GetAsync<JsonElement>($"/api/Webhook/{Uri.EscapeDataString(id!)}", cancellationToken: cancellationToken).ConfigureAwait(false);
        var problems = Problems(detail, url);
        return problems.Count == 0
            ? new("active", "The cache webhook is set up; changes made in HaloPSA evict cached reads.", WebhookId: id)
            : new("needs_update", "The cache webhook exists but doesn't match this server's settings.",
                $"Call {SetupToolName} with confirm=true to repair it.", id, problems);
    }

    internal static async Task<object> SetupAsync(HaloPsaClient client, AppConfig config, bool confirm, CancellationToken cancellationToken) {
        var status = await CheckAsync(client, config, cancellationToken).ConfigureAwait(false);
        if (!status.CanSetUp) {
            return Describe(status);
        }

        JsonElement? existing = status.WebhookId is null
            ? null
            : await client.GetAsync<JsonElement>($"/api/Webhook/{Uri.EscapeDataString(status.WebhookId)}", cancellationToken: cancellationToken).ConfigureAwait(false);
        var body = Desired(WebhookUrl(config)!, existing);
        var subscribed = existing is { } current ? EventNumbers(current) : [];
        var missingEvents = Events.Where(e => !subscribed.Contains(e.Number)).ToList();
        if (!confirm) {
            return new {
                state = status.State,
                action = status.WebhookId is null ? "create" : "update",
                message = $"Preview only; nothing was changed. Call {SetupToolName} with confirm=true to apply.",
                problems = status.Problems,
                webhook = Preview(body),
                events_to_add = missingEvents.Select(e => e.Name)
            };
        }

        body["basic_password"] = SecretEnv.Get(HaloPsaWebhookEndpoint.WebhookSecretEnv);
        var saved = await client.PostAsync<JsonElement>("/api/Webhook", new JsonArray(body), cancellationToken: cancellationToken).ConfigureAwait(false);
        var webhookId = status.WebhookId ?? SavedId(saved)
            ?? throw new InvalidOperationException("HaloPSA didn't return the new webhook's id.");
        if (missingEvents.Count > 0) {
            // HaloPSA ignores events inside the webhook body; they're notification records linked by webhook_id.
            var events = new JsonArray([.. missingEvents.Select(e => (JsonNode)new JsonObject {
                ["eventno"] = e.Number, ["name"] = e.Name, ["type"] = -2, ["filter_type"] = 2, ["delivery_method"] = 6,
                ["webhook_id"] = webhookId
            })]);
            await client.PostAsync<JsonElement>("/api/Notification", events, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        var after = await CheckAsync(client, config, cancellationToken).ConfigureAwait(false);
        return new {
            applied = status.WebhookId is null ? "created" : "updated",
            state = after.State,
            message = after.Message,
            problems = after.Problems,
            next_step = after.NextStep
        };
    }

    internal static object Describe(Status status) => new {
        state = status.State,
        message = status.Message,
        problems = status.Problems,
        next_step = status.NextStep
    };

    private static JsonElement? Find(JsonElement list, string url) {
        if (list.ValueKind != JsonValueKind.Array) {
            return null;
        }
        var webhooks = list.EnumerateArray().Where(w => w.ValueKind == JsonValueKind.Object).ToList();
        return webhooks.FirstOrDefault(w => SameUrl(Text(w, "url"), url)) is { ValueKind: JsonValueKind.Object } byUrl
            ? byUrl
            : webhooks.FirstOrDefault(w => string.Equals(Text(w, "name"), WebhookName, StringComparison.Ordinal)) is { ValueKind: JsonValueKind.Object } byName
                ? byName
                : null;
    }

    private static List<string> Problems(JsonElement webhook, string url) {
        var problems = new List<string>();
        if (!SameUrl(Text(webhook, "url"), url)) {
            problems.Add("payload URL points elsewhere");
        }
        if (!(webhook.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True)) {
            problems.Add("webhook is disabled");
        }
        if (Number(webhook, "authentication_type") != 1 ||
            !string.Equals(Text(webhook, "basic_username"), Username, StringComparison.Ordinal)) {
            problems.Add("Basic authentication username doesn't match");
        }
        if (!HasTicketIdMapping(webhook)) {
            problems.Add("payload doesn't send Request ID as ticket_id");
        }
        var subscribed = EventNumbers(webhook);
        problems.AddRange(Events.Where(e => !subscribed.Contains(e.Number)).Select(e => $"missing event: {e.Name}"));
        return problems;
    }

    private static string? SavedId(JsonElement saved) {
        var item = saved.ValueKind == JsonValueKind.Array && saved.GetArrayLength() > 0 ? saved[0] : saved;
        return item.ValueKind == JsonValueKind.Object ? Text(item, "id") : null;
    }

    private static JsonObject Desired(string url, JsonElement? existing) {
        var mappings = new JsonArray();
        if (existing is { } current) {
            foreach (var m in Array(current, "mappings")) {
                mappings.Add(JsonNode.Parse(m.GetRawText()));
            }
        }
        if (existing is not { } withMappings || !HasTicketIdMapping(withMappings)) {
            mappings.Add(new JsonObject {
                ["fiusage"] = 1, ["fiusagename"] = "Request", ["fiid"] = -1, ["finame"] = "ID", ["key"] = "ticket_id", ["send_value"] = true
            });
        }

        var body = new JsonObject {
            ["name"] = existing is { } named ? Text(named, "name") ?? WebhookName : WebhookName,
            ["type"] = 0,
            ["url"] = url,
            ["method"] = 0,
            ["content_type"] = "application/json",
            ["authentication_type"] = 1,
            ["basic_username"] = Username,
            ["payload_type"] = 1,
            ["batch_method"] = 0,
            ["active"] = true,
            ["use_lightweight_logs"] = true,
            ["mappings"] = mappings
        };
        if (existing is { } withId) {
            body["id"] = Text(withId, "id");
        }
        return body;
    }

    private static JsonObject Preview(JsonObject body) {
        var preview = (JsonObject)body.DeepClone();
        preview["basic_password"] = $"(value of {HaloPsaWebhookEndpoint.WebhookSecretEnv})";
        return preview;
    }

    private static string Username =>
        Environment.GetEnvironmentVariable(HaloPsaWebhookEndpoint.UsernameEnv) is { Length: > 0 } u ? u : HaloPsaWebhookEndpoint.DefaultUsername;

    private static bool HasTicketIdMapping(JsonElement webhook) =>
        Number(webhook, "payload_type") == 1 &&
        Array(webhook, "mappings").Any(m => Number(m, "fiusage") == 1 &&
                                            string.Equals(Text(m, "finame"), "ID", StringComparison.OrdinalIgnoreCase) &&
                                            string.Equals(Text(m, "key"), "ticket_id", StringComparison.Ordinal));

    private static HashSet<int> EventNumbers(JsonElement webhook) =>
        Array(webhook, "events").Select(e => Number(e, "eventno")).OfType<int>().ToHashSet();

    private static List<JsonElement> Array(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : [];

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : null;

    private static bool SameUrl(string? a, string b) =>
        a is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
