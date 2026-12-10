using System.Text.Json;
using HaloPsaMcp.Modules.Mcp;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class McpToolArgumentsTests {
    private static readonly JsonElement Schema = JsonElement.Parse("""
        {
          "type": "object",
          "properties": {
            "id": { "type": "integer" },
            "ticket_id": { "type": "integer" },
            "limit": { "type": "integer", "default": 25 },
            "note": { "type": ["string", "null"] },
            "rate": { "type": "number" },
            "open_only": { "type": "boolean" },
            "ids": { "type": "array" },
            "fields": {}
          },
          "required": ["id", "ticket_id"]
        }
        """);

    private static string? Problem(string arguments) =>
        McpToolArguments.Problem(Schema, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments));

    [Theory]
    [InlineData("""{"id":1,"ticket_id":2}""")]
    [InlineData("""{"id":"1","ticket_id":2,"rate":"1.5","note":null,"limit":null}""")]
    [InlineData("""{"id":1,"ticket_id":2,"fields":{"a":1},"ids":[1],"open_only":true,"unknown":"x"}""")]
    public void Arguments_that_bind_pass(string arguments) => Assert.Null(Problem(arguments));

    [Theory]
    [InlineData("""{"ticket_id":2}""", "id is required.")]
    [InlineData("""{"id":null,"ticket_id":2}""", "id is required.")]
    [InlineData("{}", "id, ticket_id are required.")]
    [InlineData("""{"id":1.5,"ticket_id":2}""", "id must be an integer.")]
    [InlineData("""{"id":1,"ticket_id":"two"}""", "ticket_id must be an integer.")]
    [InlineData("""{"id":1,"ticket_id":2,"note":5}""", "note must be a string.")]
    [InlineData("""{"id":1,"ticket_id":2,"open_only":"yes"}""", "open_only must be a boolean.")]
    [InlineData("""{"id":1,"ticket_id":2,"ids":"1,2"}""", "ids must be an array.")]
    public void Missing_or_mistyped_arguments_name_the_parameter(string arguments, string problem) =>
        Assert.Equal(problem, Problem(arguments));

    [Theory]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    public void Booleans_sent_as_strings_become_booleans(string sent, bool expected) {
        var arguments = new Dictionary<string, JsonElement> {
            ["id"] = JsonSerializer.SerializeToElement(1),
            ["ticket_id"] = JsonSerializer.SerializeToElement(2),
            ["open_only"] = JsonSerializer.SerializeToElement(sent)
        };

        McpToolArguments.Normalize(Schema, arguments);

        Assert.Equal(expected, arguments["open_only"].GetBoolean());
        Assert.Null(McpToolArguments.Problem(Schema, arguments));
    }

    [Fact]
    public void Other_strings_and_non_boolean_parameters_are_left_alone() {
        var arguments = new Dictionary<string, JsonElement> {
            ["open_only"] = JsonSerializer.SerializeToElement("yes"),
            ["note"] = JsonSerializer.SerializeToElement("true")
        };

        McpToolArguments.Normalize(Schema, arguments);

        Assert.Equal("yes", arguments["open_only"].GetString());
        Assert.Equal("true", arguments["note"].GetString());
    }

    [Fact]
    public void Missing_arguments_are_checked_like_an_empty_object() =>
        Assert.Equal("id, ticket_id are required.", McpToolArguments.Problem(Schema, null));

    [Fact]
    public void The_SDK_binding_error_is_recognised_and_cleaned() {
        var ex = new ArgumentException("The arguments dictionary is missing a value for the required parameter 'id'.", "arguments");

        Assert.True(McpToolArguments.IsBindingError(ex));
        Assert.Equal("The arguments dictionary is missing a value for the required parameter 'id'.", McpToolArguments.BindingMessage(ex));
        Assert.False(McpToolArguments.IsBindingError(new ArgumentException("other")));
    }
}
