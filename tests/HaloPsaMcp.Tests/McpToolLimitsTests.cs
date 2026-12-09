using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Mcp;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class McpToolLimitsTests {
    [Fact]
    public void Short_text_is_left_alone() {
        Assert.Equal("hello", ApiOutputLimiter.LimitText("hello", 100));
    }

    [Fact]
    public void Plain_text_is_cut_with_a_note() {
        var text = ApiOutputLimiter.LimitText(new string('a', 5_000), 1_000);

        Assert.True(text.Length <= 1_000);
        Assert.StartsWith("aaaa", text, StringComparison.Ordinal);
        Assert.Contains("[truncated: the result was 5000 characters", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_is_not_cut_inside_a_surrogate_pair() {
        var keep = ApiOutputLimiter.LimitText(new string('a', 2_000), 1_000).IndexOf('\n', StringComparison.Ordinal);
        var text = new string('a', keep - 1) + "\U0001F600" + new string('a', 2_000);

        var limited = ApiOutputLimiter.LimitText(text, 1_000);

        Assert.Equal(keep - 1, limited.IndexOf('\n', StringComparison.Ordinal));
    }

    [Fact]
    public void Json_objects_keep_whole_records() {
        var rows = Enumerable.Range(1, 500).Select(i => new { id = i, name = new string('n', 100) });
        var json = JsonSerializer.Serialize(new { count = 500, rows });

        var text = ApiOutputLimiter.LimitText(json, 10_000);

        Assert.True(text.Length <= 10_000);
        using var doc = JsonDocument.Parse(text);
        Assert.InRange(doc.RootElement.GetProperty("rows").GetArrayLength(), 1, 499);
        Assert.Contains("Showing", doc.RootElement.GetProperty("truncated").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Result_text_blocks_share_one_budget() {
        var result = new CallToolResult {
            Content = [
                new TextContentBlock { Text = new string('a', 800) },
                new TextContentBlock { Text = new string('b', 3_000) }
            ]
        };

        McpToolLimits.LimitText(result, 2_000);

        Assert.Equal(800, ((TextContentBlock)result.Content[0]).Text.Length);
        Assert.True(((TextContentBlock)result.Content[1]).Text.Length <= 1_200);
    }

    [Theory]
    [InlineData(null, 200)]
    [InlineData("45", 45)]
    [InlineData("230", 230)]
    public void Call_timeout_reads_the_setting(string? raw, int seconds) {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [McpToolLimits.CallTimeoutEnv] = raw })
            .Build();

        Assert.Equal(TimeSpan.FromSeconds(seconds), McpToolLimits.FromConfiguration(configuration).CallTimeout);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("231")]
    [InlineData("soon")]
    public void Invalid_call_timeouts_are_refused(string raw) {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [McpToolLimits.CallTimeoutEnv] = raw })
            .Build();

        Assert.Throws<InvalidOperationException>(() => McpToolLimits.FromConfiguration(configuration));
    }
}
