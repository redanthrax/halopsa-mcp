using System.Reflection;
using System.Text;
using HaloPsaMcp.Modules.Mcp;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

public class McpToolsetsTests {
    internal static readonly string[] RemovedTools = [
        "halopsa_get_login_url", "halopsa_capabilities", "halopsa_get_outcomes", "halopsa_list_statuses",
        "halopsa_list_request_types", "halopsa_db_domains", "halopsa_db_tables", "halopsa_db_columns", "halopsa_db_search",
        "halopsa_db_erd"
    ];

    private static McpToolsets Parse(string? toolsets = null, string? enabled = null) =>
        McpToolsets.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [McpToolsets.ToolsetsEnv] = toolsets,
            [McpToolsets.EnabledToolsEnv] = enabled
        }).Build());

    internal static IEnumerable<(MethodInfo Method, string Name, McpServerToolAttribute Tool)> ToolMethods() =>
        typeof(HaloPsaMcpTools).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(m => (Method: m, Tool: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(t => t.Tool is not null)
            .Select(t => (t.Method, t.Tool!.Name ?? SnakeCase(t.Method.Name), t.Tool!));

    private static string SnakeCase(string name) {
        var sb = new StringBuilder();
        foreach (var c in name) {
            if (char.IsUpper(c) && sb.Length > 0) {
                sb.Append('_');
            }
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    [Fact]
    public void Every_tool_has_a_toolset_and_every_toolset_entry_is_a_tool() {
        var tools = ToolMethods().Select(t => t.Name).ToHashSet();

        Assert.DoesNotContain(tools, t => !McpToolsets.Tools.ContainsKey(t));
        Assert.DoesNotContain(McpToolsets.Tools.Keys, t => !tools.Contains(t));
        Assert.DoesNotContain(RemovedTools, tools.Contains);
    }

    [Fact]
    public void Write_tools_are_annotated_as_writes_and_reads_as_read_only() {
        var tools = ToolMethods().ToList();

        Assert.All(tools.Where(t => McpToolsets.IsWrite(t.Name)), t => Assert.False(t.Tool.ReadOnly, t.Name));
        Assert.All(tools.Where(t => t.Tool.ReadOnly), t => Assert.False(McpToolsets.IsWrite(t.Name), t.Name));
        var writesToHaloPsa = tools.Where(t => !t.Tool.ReadOnly && t.Tool.OpenWorld).Select(t => t.Name).ToHashSet();
        Assert.Equal(
            writesToHaloPsa.Except(["halopsa_api_invoke", "halopsa_setup_cache_webhook"]).Order(StringComparer.Ordinal),
            McpToolsets.Tools.Where(t => t.Value.Writes).Select(t => t.Key).Order(StringComparer.Ordinal));
        Assert.True(tools.Single(t => t.Name == "halopsa_delete_timesheet_event").Tool.Destructive);
        Assert.False(tools.Single(t => t.Name == "halopsa_add_action").Tool.Destructive);
    }

    [Fact]
    public void Defaults_offer_every_toolset_but_events() {
        var toolsets = Parse();

        Assert.Equal(McpToolsets.Defaults.Order(StringComparer.Ordinal), toolsets.EnabledToolsets.Order(StringComparer.Ordinal));
        Assert.True(toolsets.IsAllowed("halopsa_list_tickets"));
        Assert.True(toolsets.IsAllowed("halopsa_api_get"));
        Assert.True(toolsets.IsAllowed("halopsa_list_invoices"));
        Assert.True(toolsets.IsAllowed("halopsa_list_projects"));
        Assert.True(toolsets.IsAllowed("halopsa_list_quotes"));
        Assert.False(toolsets.IsAllowed("halopsa_events_list"));
        Assert.False(toolsets.IsAllowed("halopsa_get_login_url"));
    }

    [Fact]
    public void Events_join_the_defaults_only_with_the_webhook_receiver() {
        static McpToolsets WithReceiver(string? toolsets) =>
            McpToolsets.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                [McpToolsets.ToolsetsEnv] = toolsets
            }).Build(), webhookReceiver: true);

        Assert.False(Parse().IsAllowed("halopsa_events_list"));
        Assert.True(Parse("default,events").IsAllowed("halopsa_events_claim"));
        Assert.True(WithReceiver(null).IsAllowed("halopsa_events_list"));
        Assert.True(WithReceiver("default").IsAllowed("halopsa_events_complete"));
        Assert.False(WithReceiver("core").IsAllowed("halopsa_events_list"));
        Assert.False(McpToolsets.IsWrite("halopsa_events_claim"));
        Assert.False(McpToolsets.IsWrite("halopsa_events_complete"));
    }

    [Theory]
    [InlineData("default,billing", "halopsa_list_invoices", true)]
    [InlineData("default,billing", "halopsa_list_quotes", true)]
    [InlineData("core,billing", "halopsa_list_projects", false)]
    [InlineData("sales", "halopsa_list_quotes", true)]
    [InlineData("sales", "halopsa_list_tickets", false)]
    [InlineData(" Tickets , CORE ", "halopsa_auth_status", true)]
    [InlineData("all", "halopsa_get_invoice", true)]
    public void Opt_in_toolsets_add_their_tools(string toolsets, string tool, bool allowed) =>
        Assert.Equal(allowed, Parse(toolsets).IsAllowed(tool));

    [Fact]
    public void An_unknown_toolset_fails() {
        var ex = Assert.Throws<InvalidOperationException>(() => Parse("core,invoices"));

        Assert.Contains("Unknown toolset 'invoices'", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("workflow")]
    [InlineData("triggers")]
    [InlineData("playbooks")]
    public void A_removed_toolset_fails_and_points_at_the_migration_guide(string name) {
        var ex = Assert.Throws<InvalidOperationException>(() => Parse($"default,{name}"));

        Assert.Contains($"The '{name}' toolset", ex.Message, StringComparison.Ordinal);
        Assert.Contains("MIGRATION-4.0.md", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Enabled_tools_narrow_the_enabled_toolsets() {
        var toolsets = Parse(enabled: "halopsa_list_tickets, GetTicket, auth_status");

        Assert.True(toolsets.IsAllowed("halopsa_list_tickets"));
        Assert.True(toolsets.IsAllowed("halopsa_get_ticket"));
        Assert.True(toolsets.IsAllowed("halopsa_auth_status"));
        Assert.False(toolsets.IsAllowed("halopsa_add_action"));
    }

    [Fact]
    public void Enabled_tools_must_exist_and_be_in_an_enabled_toolset() {
        var removed = Assert.Throws<InvalidOperationException>(() => Parse(enabled: "halopsa_list_statuses"));
        var optIn = Assert.Throws<InvalidOperationException>(() => Parse("core", "halopsa_list_invoices"));

        Assert.Contains("isn't a tool", removed.Message, StringComparison.Ordinal);
        Assert.Contains("billing", optIn.Message, StringComparison.Ordinal);
        Assert.True(Parse(enabled: "halopsa_list_invoices").IsAllowed("halopsa_list_invoices"));
    }
}
