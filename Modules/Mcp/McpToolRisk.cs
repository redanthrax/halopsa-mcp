using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using ModelContextProtocol.Protocol;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>What a tool call changes when it is not a read.</summary>
internal enum McpToolTarget {
    HaloPsa,
    Server,
    External
}

internal sealed record McpToolRiskInfo(ApiRiskTier Tier, McpToolTarget Target);

/// <summary>Adds the call's risk tier, what it changes and whether it was only a preview to a tool result's <c>_meta</c>.</summary>
internal static class McpToolRisk {
    internal const string MetaKey = "halopsa/risk";

    private const string SetupCacheWebhookTool = "halopsa_setup_cache_webhook";
    private const string TriggerFireTool = "halopsa_trigger_fire";
    private const string PlaybooksLearnTool = "halopsa_playbooks_learn";

    /// <summary>Every tool that is not read-only, and the read-only tools that are not plain reads.</summary>
    internal static readonly IReadOnlyDictionary<string, McpToolRiskInfo> Tools = BuildTools();

    private static Dictionary<string, McpToolRiskInfo> BuildTools() {
        var tools = new Dictionary<string, McpToolRiskInfo>(StringComparer.Ordinal);
        void Add(ApiRiskTier tier, McpToolTarget target, params string[] names) {
            foreach (var name in names) {
                tools["halopsa_" + name] = new McpToolRiskInfo(tier, target);
            }
        }

        Add(ApiRiskTier.ReadSensitive, McpToolTarget.HaloPsa, "query");
        Add(ApiRiskTier.Write, McpToolTarget.HaloPsa,
            "create_ticket", "update_ticket", "add_action", "upload_attachment", "link_tickets",
            "create_user", "update_user", "create_asset", "update_asset",
            "create_timesheet", "update_timesheet", "upsert_timesheet_event", "create_appointment", "update_appointment",
            "create_kb_article", "update_kb_article", "workflow_proposal_approve");
        Add(ApiRiskTier.Destructive, McpToolTarget.HaloPsa, "delete_timesheet_event", "delete_appointment", "api_invoke");
        Add(ApiRiskTier.Admin, McpToolTarget.HaloPsa, "setup_cache_webhook");
        Add(ApiRiskTier.SideEffect, McpToolTarget.External, "trigger_fire");
        Add(ApiRiskTier.Write, McpToolTarget.Server,
            "clear_cache", "events_claim", "events_complete", "playbook_upsert", "playbooks_learn",
            "workflow_proposal_create", "workflow_proposal_reject");
        Add(ApiRiskTier.Destructive, McpToolTarget.Server, "playbook_delete");
        return tools;
    }

    internal static void Annotate(CallToolResult result, Tool tool, IDictionary<string, JsonElement>? arguments) {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(tool);
        var readOnly = tool.Annotations?.ReadOnlyHint ?? false;
        var risk = new JsonObject {
            ["tier"] = ApiTiers.Name(Tier(result, tool.Name, readOnly, arguments)),
            ["read_only"] = readOnly,
            ["destructive"] = !readOnly && (tool.Annotations?.DestructiveHint ?? true)
        };
        if (Info(tool.Name, readOnly) is { Tier: not (ApiRiskTier.Read or ApiRiskTier.ReadSensitive) } info) {
            risk["changes"] = info.Target switch {
                McpToolTarget.Server => "server",
                McpToolTarget.External => "external",
                _ => "halopsa"
            };
        }
        if (IsPreview(result, tool.Name, arguments)) {
            risk["preview"] = true;
        }
        result.Meta ??= [];
        result.Meta[MetaKey] = risk;
    }

    internal static ApiRiskTier Tier(CallToolResult result, string tool, bool readOnly, IDictionary<string, JsonElement>? arguments) {
        if (tool is ApiRawAccess.GetTool or ApiRawAccess.InvokeTool && Reported(result) is { } reported
            && ApiTiers.Parse(reported.Tier) is { } tier) {
            return tier;
        }
        var info = Info(tool, readOnly) ?? new McpToolRiskInfo(ApiRiskTier.Destructive, McpToolTarget.HaloPsa);
        return info.Tier == ApiRiskTier.Write && SendsEmail(arguments) ? ApiRiskTier.SideEffect : info.Tier;
    }

    private static McpToolRiskInfo? Info(string tool, bool readOnly) =>
        Tools.TryGetValue(tool, out var info) ? info
        : readOnly ? new McpToolRiskInfo(ApiRiskTier.Read, McpToolTarget.HaloPsa)
        : null;

    private static bool IsPreview(CallToolResult result, string tool, IDictionary<string, JsonElement>? arguments) => tool switch {
        SetupCacheWebhookTool => !Flag(arguments, "confirm", false),
        TriggerFireTool => Flag(arguments, "dry_run", true),
        PlaybooksLearnTool => !Has(arguments, "ticket_id") && Flag(arguments, "dry_run", true),
        ApiRawAccess.InvokeTool => Reported(result)?.DryRun == true,
        _ => false
    };

    private static bool SendsEmail(IDictionary<string, JsonElement>? arguments) =>
        Flag(arguments, "send_email", false)
        || arguments is not null && arguments.TryGetValue("email_to", out var to)
            && to.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(to.GetString());

    private static bool Has(IDictionary<string, JsonElement>? arguments, string name) =>
        arguments is not null && arguments.TryGetValue(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static bool Flag(IDictionary<string, JsonElement>? arguments, string name, bool fallback) {
        if (arguments is null || !arguments.TryGetValue(name, out var value)) {
            return fallback;
        }
        return value.ValueKind switch {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => fallback
        };
    }

    private static (string? Tier, bool DryRun)? Reported(CallToolResult result) {
        if (result.Content.FirstOrDefault() is not TextContentBlock { Text: { } text }) {
            return null;
        }
        try {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) {
                return null;
            }
            var tier = root.TryGetProperty("tier", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var dryRun = root.TryGetProperty("dry_run", out var d) && d.ValueKind == JsonValueKind.True;
            return (tier, dryRun);
        } catch (JsonException) {
            return null;
        }
    }
}
