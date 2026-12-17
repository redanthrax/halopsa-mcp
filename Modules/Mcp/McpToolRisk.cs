using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using ModelContextProtocol.Protocol;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>Adds the call's risk tier and annotation hints to a tool result's <c>_meta</c>.</summary>
internal static class McpToolRisk {
    internal const string MetaKey = "halopsa/risk";

    internal static void Annotate(CallToolResult result, Tool tool, IDictionary<string, JsonElement>? arguments) {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(tool);
        var readOnly = tool.Annotations?.ReadOnlyHint ?? false;
        var destructive = !readOnly && (tool.Annotations?.DestructiveHint ?? true);
        var risk = new JsonObject {
            ["tier"] = ApiTiers.Name(Tier(result, tool.Name, readOnly, destructive, arguments)),
            ["read_only"] = readOnly,
            ["destructive"] = destructive
        };
        result.Meta ??= [];
        result.Meta[MetaKey] = risk;
    }

    internal static ApiRiskTier Tier(
        CallToolResult result, string tool, bool readOnly, bool destructive, IDictionary<string, JsonElement>? arguments) {
        if (tool is ApiRawAccess.GetTool or ApiRawAccess.InvokeTool && ReportedTier(result) is { } reported) {
            return reported;
        }
        if (readOnly) {
            return ApiRiskTier.Read;
        }
        if (destructive) {
            return ApiRiskTier.Destructive;
        }
        return SendsEmail(arguments) ? ApiRiskTier.SideEffect : ApiRiskTier.Write;
    }

    private static bool SendsEmail(IDictionary<string, JsonElement>? arguments) {
        if (arguments is null) {
            return false;
        }
        if (arguments.TryGetValue("send_email", out var send) && (send.ValueKind == JsonValueKind.True
            || send.ValueKind == JsonValueKind.String && bool.TryParse(send.GetString(), out var parsed) && parsed)) {
            return true;
        }
        return arguments.TryGetValue("email_to", out var to)
            && to.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(to.GetString());
    }

    private static ApiRiskTier? ReportedTier(CallToolResult result) {
        if (result.Content.FirstOrDefault() is not TextContentBlock { Text: { } text }) {
            return null;
        }
        try {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("tier", out var tier) && tier.ValueKind == JsonValueKind.String
                ? ApiTiers.Parse(tier.GetString())
                : null;
        } catch (JsonException) {
            return null;
        }
    }
}
