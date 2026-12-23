using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal enum ElicitationOutcome {
    Unsupported,
    Confirmed,
    Declined
}

/// <summary>
/// Helpers for optional standard MCP client interactions: progress notifications (<c>notifications/progress</c>)
/// and interactive form elicitation (<c>elicitation/create</c>) with transparent fallback.
/// </summary>
internal static class McpInteractions {
    internal static void ReportProgress(
        IProgress<ProgressNotificationValue>? progress, float current, float total, string message) {
        progress?.Report(new ProgressNotificationValue {
            Progress = current,
            Total = total,
            Message = message
        });
    }

    internal static bool CanAsk(McpServer? server) => server?.ClientCapabilities?.Elicitation?.Form is not null;

    internal static async Task<ElicitationOutcome> TryConfirmAsync(
        McpServer? server, string message, CancellationToken cancellationToken) {
        if (server is null || !CanAsk(server)) {
            return ElicitationOutcome.Unsupported;
        }
        try {
            var request = new ElicitRequestParams {
                Message = message,
                RequestedSchema = new ElicitRequestParams.RequestSchema {
                    Properties = {
                        ["confirm"] = new ElicitRequestParams.BooleanSchema {
                            Title = "Confirm",
                            Description = "Check to proceed with this HaloPSA change.",
                            Default = false
                        }
                    },
                    Required = ["confirm"]
                }
            };
            var result = await server.ElicitAsync(request, cancellationToken).ConfigureAwait(false);
            if (!result.IsAccepted || result.Content is null || !result.Content.TryGetValue("confirm", out var value)) {
                return ElicitationOutcome.Declined;
            }
            return value.ValueKind == JsonValueKind.True ? ElicitationOutcome.Confirmed : ElicitationOutcome.Declined;
        } catch (Exception ex) when (ex is McpException or InvalidOperationException or NotSupportedException) {
            return ElicitationOutcome.Unsupported;
        }
    }

    /// <summary>Drops the confirmation token from a dry run so only a person, not the model, can approve the write.</summary>
    internal static string WithoutConfirmationToken(string json, string nextStep) {
        try {
            if (JsonNode.Parse(json) is not JsonObject root || !root.ContainsKey("confirmation_token")) {
                return json;
            }
            root.Remove("confirmation_token");
            root.Remove("expires_at");
            root["next_step"] = nextStep;
            return ApiOutputLimiter.Render(root, "body");
        } catch (JsonException) {
            return json;
        }
    }

    private const int PromptValueChars = 300;
    private const int PromptDetailChars = 4_000;

    private static readonly JsonSerializerOptions PromptJson = new() {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Renders JSON for a confirmation prompt: long values are cut, the shortest fields come first, and anything left out is counted.</summary>
    internal static string Describe(JsonNode? node, int maxValueChars = PromptValueChars) {
        var text = Shorten(node, maxValueChars)?.ToJsonString(PromptJson) ?? "null";
        var count = node is JsonArray { Count: > 1 } items ? $"({items.Count} records) " : "";
        return count + Cut(text, PromptDetailChars);
    }

    private static JsonNode? Shorten(JsonNode? node, int maxValueChars) =>
        node switch {
            null => null,
            JsonObject obj => new JsonObject(obj
                .Select(p => KeyValuePair.Create(p.Key, Shorten(p.Value, maxValueChars)))
                .OrderBy(p => p.Value?.ToJsonString().Length ?? 0)),
            JsonArray array => new JsonArray([.. array.Select(item => Shorten(item, maxValueChars))]),
            JsonValue value when value.GetValueKind() == JsonValueKind.String => JsonValue.Create(Cut(value.GetValue<string>(), maxValueChars)),
            _ => node.DeepClone()
        };

    private static string Cut(string text, int max) =>
        text.Length <= max ? text : $"{text[..max]}… [{text.Length - max} more characters not shown]";

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static bool TryExtractPendingConfirmation(string json, out string token, out string summary) {
        token = "";
        summary = "";
        try {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "confirmation_token") is not { Length: > 0 } pending
                || string.IsNullOrWhiteSpace(pending)) {
                return false;
            }
            token = pending;
            var request = Text(root, "request") ?? Text(root, "operation") ?? "HaloPSA write";
            var tier = Text(root, "tier") ?? "write";
            var text = new StringBuilder($"Confirm HaloPSA {request} (risk tier: {tier}).");
            var reasons = root.TryGetProperty("why", out var why) && why.ValueKind == JsonValueKind.Array
                ? why.EnumerateArray().Where(w => w.ValueKind == JsonValueKind.String).Select(w => w.GetString()).ToList()
                : [];
            if (Text(root, "reason") is { Length: > 0 } reason) {
                reasons.Insert(0, reason);
            }
            if (reasons.Count > 0) {
                text.Append(" Reason: ").Append(string.Join("; ", reasons));
            }
            if (root.TryGetProperty("target", out var target) && target.ValueKind != JsonValueKind.Null) {
                text.Append("\nTarget: ").Append(Describe(JsonSerializer.SerializeToNode(target)));
            }
            if (root.TryGetProperty("body", out var body) && body.ValueKind != JsonValueKind.Null) {
                text.Append("\nBody: ").Append(Describe(JsonSerializer.SerializeToNode(body)));
            }
            if (Text(root, "truncated") is { } truncated) {
                text.Append("\nNot everything is shown: ").Append(truncated);
            }
            summary = text.ToString();
            return true;
        } catch (JsonException) {
            return false;
        }
    }
}
