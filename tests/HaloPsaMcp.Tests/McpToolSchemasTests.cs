using System.Text.Json;
using HaloPsaMcp.Modules.Mcp;
using Xunit;

namespace HaloPsaMcp.Tests;

public class McpToolSchemasTests {
    [Fact]
    public void Optional_nullable_parameters_drop_the_null_type_default_and_Optional_prefix() {
        var schema = JsonElement.Parse("""
            {"type":"object","properties":{
              "agent_id":{"description":"Agent id","type":"string"},
              "search":{"description":"Optional case-insensitive substring","type":["string","null"],"default":null},
              "site_id":{"description":"Optional site id","type":["integer","null"],"default":null},
              "detail":{"description":"Include more","type":"boolean","default":false},
              "query":{"description":"Optional query"}},
             "required":["agent_id"]}
            """);

        var compact = McpToolSchemas.Compact(schema).GetRawText();

        Assert.Equal(
            """{"type":"object","properties":{"agent_id":{"description":"Agent id","type":"string"},"search":{"description":"Case-insensitive substring","type":"string"},"site_id":{"description":"Site id","type":"integer"},"detail":{"description":"Include more","type":"boolean","default":false},"query":{"description":"Query"}},"required":["agent_id"]}""",
            compact);
    }

    [Fact]
    public void Arguments_still_accept_explicit_nulls_after_compaction() {
        var schema = McpToolSchemas.Compact(JsonElement.Parse("""{"type":"object","properties":{"search":{"type":["string","null"],"default":null}}}"""));
        var arguments = new Dictionary<string, JsonElement> { ["search"] = JsonElement.Parse("null") };

        Assert.Null(McpToolArguments.Problem(schema, arguments));
    }
}
