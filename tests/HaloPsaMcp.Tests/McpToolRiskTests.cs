using System.Text.Json;
using HaloPsaMcp.Modules.Mcp;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class McpToolRiskTests {
    private static CallToolResult Result(string text) => new() { Content = [new TextContentBlock { Text = text }] };

    private static Tool Tool(string name, bool readOnly, bool destructive) =>
        new() { Name = name, Annotations = new ToolAnnotations { ReadOnlyHint = readOnly, DestructiveHint = destructive } };

    private static JsonElement Risk(CallToolResult result) =>
        JsonSerializer.SerializeToElement(result.Meta![McpToolRisk.MetaKey]);

    [Fact]
    public void Read_only_tools_are_read() {
        var result = Result("{}");

        McpToolRisk.Annotate(result, Tool("halopsa_get_ticket", readOnly: true, destructive: false), null);

        var risk = Risk(result);
        Assert.Equal("read", risk.GetProperty("tier").GetString());
        Assert.True(risk.GetProperty("read_only").GetBoolean());
        Assert.False(risk.GetProperty("destructive").GetBoolean());
    }

    [Theory]
    [InlineData("{}", "write")]
    [InlineData("""{"send_email":true}""", "side-effect")]
    [InlineData("""{"send_email":"true"}""", "side-effect")]
    [InlineData("""{"send_email":false,"email_to":"a@example.com"}""", "side-effect")]
    [InlineData("""{"email_to":" "}""", "write")]
    public void Writes_that_email_are_side_effects(string arguments, string tier) {
        var result = Result("{}");
        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments);

        McpToolRisk.Annotate(result, Tool("halopsa_add_action", readOnly: false, destructive: false), args);

        Assert.Equal(tier, Risk(result).GetProperty("tier").GetString());
    }

    [Fact]
    public void Destructive_tools_are_destructive() {
        var result = Result("{}");

        McpToolRisk.Annotate(result, Tool("halopsa_delete_appointment", readOnly: false, destructive: true), null);

        Assert.Equal("destructive", Risk(result).GetProperty("tier").GetString());
    }

    [Theory]
    [InlineData("""{"executed":true,"operation":"POST /Tickets","tier":"write"}""", "write")]
    [InlineData("""{"dry_run":true,"operation":"DELETE /Tickets/{id}","tier":"destructive"}""", "destructive")]
    [InlineData("not json", "destructive")]
    public void Raw_api_calls_report_the_operation_tier(string text, string tier) {
        var result = Result(text);

        McpToolRisk.Annotate(result, Tool("halopsa_api_invoke", readOnly: false, destructive: true), null);

        Assert.Equal(tier, Risk(result).GetProperty("tier").GetString());
    }

    [Fact]
    public void Other_tools_ignore_a_tier_in_their_text() {
        var result = Result("""{"tier":"destructive"}""");

        McpToolRisk.Annotate(result, Tool("halopsa_api_search", readOnly: true, destructive: false), null);

        Assert.Equal("read", Risk(result).GetProperty("tier").GetString());
    }
}
