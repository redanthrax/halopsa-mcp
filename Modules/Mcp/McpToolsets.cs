using System.Text;

namespace HaloPsaMcp.Modules.Mcp;

internal sealed record McpToolInfo(IReadOnlyList<string> Toolsets, bool Writes);

/// <summary>The toolset each MCP tool belongs to, and which tools a deployment exposes.</summary>
internal sealed class McpToolsets {
    internal const string ToolsetsEnv = "MCP_TOOLSETS";
    internal const string EnabledToolsEnv = "MCP_ENABLED_TOOLS";

    internal const string Core = "core";
    internal const string Api = "api";
    internal const string Tickets = "tickets";
    internal const string Crm = "crm";
    internal const string Assets = "assets";
    internal const string Time = "time";
    internal const string Kb = "kb";
    internal const string Reporting = "reporting";
    internal const string Sales = "sales";
    internal const string Billing = "billing";
    internal const string Events = "events";
    internal const string Workflow = "workflow";
    internal const string Triggers = "triggers";
    internal const string Playbooks = "playbooks";

    internal static readonly string[] Defaults = [Core, Api, Tickets, Crm, Assets, Time, Kb, Reporting];
    internal static readonly string[] OptIn = [Events, Workflow, Triggers, Playbooks, Sales, Billing];
    internal static readonly string[] All = [.. Defaults, .. OptIn];

    internal static readonly IReadOnlyDictionary<string, McpToolInfo> Tools = BuildTools();

    private readonly HashSet<string> _toolsets;
    private readonly HashSet<string>? _enabledTools;

    private McpToolsets(HashSet<string> toolsets, HashSet<string>? enabledTools) {
        _toolsets = toolsets;
        _enabledTools = enabledTools;
    }

    public IReadOnlySet<string> EnabledToolsets => _toolsets;

    public bool IsAllowed(string toolName) =>
        Tools.TryGetValue(toolName, out var info)
        && info.Toolsets.Any(_toolsets.Contains)
        && (_enabledTools is null || _enabledTools.Contains(toolName));

    internal static bool IsWrite(string toolName) => Tools.TryGetValue(toolName, out var info) && info.Writes;

    /// <summary>The default toolsets; <see cref="Events"/>, <see cref="Workflow"/>, <see cref="Triggers"/>, and <see cref="Playbooks"/> join automatically when configured.</summary>
    internal static string[] DefaultsFor(bool webhookReceiver, bool workflow = false, bool triggers = false, bool playbooks = false) =>
        [.. Defaults,
            .. webhookReceiver ? [Events] : Array.Empty<string>(),
            .. workflow ? [Workflow] : Array.Empty<string>(),
            .. triggers ? [Triggers] : Array.Empty<string>(),
            .. playbooks ? [Playbooks] : Array.Empty<string>()];

    internal static McpToolsets FromConfiguration(
        IConfiguration configuration, bool webhookReceiver = false, bool workflow = false, bool triggers = false, bool playbooks = false) {
        ArgumentNullException.ThrowIfNull(configuration);
        var toolsets = ParseToolsets(configuration[ToolsetsEnv], DefaultsFor(webhookReceiver, workflow, triggers, playbooks));
        var enabled = ParseEnabledTools(configuration[EnabledToolsEnv], toolsets);
        return new McpToolsets(toolsets, enabled);
    }

    private static HashSet<string> ParseToolsets(string? raw, string[] defaults) {
        var names = (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0) {
            return [.. defaults];
        }
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names.Select(n => n.ToLowerInvariant())) {
            switch (name) {
                case "all":
                    result.UnionWith(All);
                    break;
                case "default":
                    result.UnionWith(defaults);
                    break;
                default:
                    if (!All.Contains(name, StringComparer.Ordinal)) {
                        throw new InvalidOperationException(
                            $"Unknown toolset '{name}' in {ToolsetsEnv}. Toolsets: {string.Join(", ", All)}; " +
                            "\"default\" adds the default ones and \"all\" every one.");
                    }
                    result.Add(name);
                    break;
            }
        }
        return result;
    }

    private static HashSet<string>? ParseEnabledTools(string? raw, HashSet<string> toolsets) {
        var names = (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (names.Length == 0) {
            return null;
        }
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names.Select(NormalizeName)) {
            if (!Tools.TryGetValue(name, out var info)) {
                throw new InvalidOperationException(
                    $"{EnabledToolsEnv} names '{name}', which isn't a tool on this server. " +
                    "See docs/MIGRATION-2.0.md for renamed and removed tools.");
            }
            if (!info.Toolsets.Any(toolsets.Contains)) {
                throw new InvalidOperationException(
                    $"{EnabledToolsEnv} names '{name}' from the {string.Join("/", info.Toolsets)} toolset, " +
                    $"which {ToolsetsEnv} doesn't enable.");
            }
            result.Add(name);
        }
        return result;
    }

    internal static string NormalizeName(string name) {
        if (name.StartsWith("halopsa_", StringComparison.OrdinalIgnoreCase)) {
            return name.ToLowerInvariant();
        }
        if (name.StartsWith("Halopsa", StringComparison.Ordinal)) {
            return ToSnakeCase(name);
        }
        return "halopsa_" + ToSnakeCase(name);
    }

    private static string ToSnakeCase(string name) {
        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++) {
            var c = name[i];
            if (char.IsUpper(c) && i > 0) {
                sb.Append('_');
            }
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static Dictionary<string, McpToolInfo> BuildTools() {
        var tools = new Dictionary<string, McpToolInfo>(StringComparer.Ordinal);
        void Add(string toolset, bool writes, params string[] names) {
            foreach (var name in names) {
                tools["halopsa_" + name] = new McpToolInfo([toolset], writes);
            }
        }

        Add(Core, false, "setup", "auth_status", "whoami", "clear_cache", "setup_cache_webhook");
        Add(Api, false, "api_search", "api_describe", "api_get", "api_invoke");
        Add(Tickets, false, "list_tickets", "get_ticket", "list_actions", "list_lookups", "get_ticket_type", "get_outcome",
            "list_attachments", "download_attachment");
        Add(Tickets, true, "create_ticket", "update_ticket", "add_action", "upload_attachment", "link_tickets");
        Add(Crm, false, "list_clients", "get_client", "list_sites", "list_users", "get_user", "list_agents", "list_contracts");
        Add(Crm, true, "create_user", "update_user");
        Add(Assets, false, "list_assets", "get_asset");
        Add(Assets, true, "create_asset", "update_asset");
        Add(Time, false, "get_timesheet", "list_timesheet_events", "list_appointments");
        Add(Time, true, "create_timesheet", "update_timesheet", "upsert_timesheet_event", "delete_timesheet_event",
            "create_appointment", "update_appointment", "delete_appointment");
        Add(Kb, false, "list_kb_articles", "get_kb_article");
        Add(Kb, true, "create_kb_article", "update_kb_article");
        Add(Reporting, false, "query", "get_schema", "db_catalog", "db_reference", "get_contract_utilisation",
            "list_reports", "get_report_definition", "run_report", "list_surveys");
        Add(Sales, false, "list_projects", "list_opportunities");
        Add(Billing, false, "list_invoices", "get_invoice", "list_items", "list_recurring_invoices");
        Add(Events, false, "events_list", "events_claim", "events_complete");
        Add(Workflow, false, "workflow_proposals_list", "workflow_proposal_reject");
        Add(Workflow, true, "workflow_proposal_approve", "workflow_proposal_create");
        Add(Triggers, false, "triggers_list");
        Add(Triggers, true, "trigger_fire");
        Add(Playbooks, false, "playbooks_list", "playbook_get", "playbook_match");
        Add(Playbooks, true, "playbook_upsert", "playbook_delete", "playbooks_learn");
        tools["halopsa_list_slas"] = new McpToolInfo([Tickets, Reporting], false);
        foreach (var quoteTool in new[] { "halopsa_list_quotes", "halopsa_get_quote" }) {
            tools[quoteTool] = new McpToolInfo([Sales, Billing], false);
        }
        return tools;
    }
}
