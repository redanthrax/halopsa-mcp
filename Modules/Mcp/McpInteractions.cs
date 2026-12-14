using System.Text.Json;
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

    internal static async Task<ElicitationOutcome> TryConfirmAsync(
        McpServer? server, string message, CancellationToken cancellationToken) {
        if (server?.ClientCapabilities?.Elicitation?.Form is null) {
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

    internal static bool TryExtractPendingConfirmation(string json, out string token, out string summary) {
        token = "";
        summary = "";
        try {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("confirmation_token", out var tokenEl)
                || tokenEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(tokenEl.GetString())) {
                return false;
            }
            token = tokenEl.GetString()!;
            var op = root.TryGetProperty("operation", out var opEl) && opEl.ValueKind == JsonValueKind.String
                ? opEl.GetString()
                : "HaloPSA write";
            var tier = root.TryGetProperty("tier", out var tierEl) && tierEl.ValueKind == JsonValueKind.String
                ? tierEl.GetString()
                : "write";
            var reason = root.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
                ? reasonEl.GetString()
                : null;
            summary = reason is { Length: > 0 }
                ? $"Confirm HaloPSA {op} (risk tier: {tier}). Reason: {reason}"
                : $"Confirm HaloPSA {op} (risk tier: {tier}).";
            return true;
        } catch (JsonException) {
            return false;
        }
    }
}
