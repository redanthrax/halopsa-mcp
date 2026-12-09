using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Mcp;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class McpToolLimitsTests {
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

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
    public void Top_level_arrays_keep_whole_items_and_a_note_line() {
        var json = JsonSerializer.Serialize(Enumerable.Range(1, 500).Select(i => new { id = i, subject = new string('s', 300) }));

        var text = ApiOutputLimiter.LimitText(json, 20_000);

        Assert.True(text.Length <= 20_000, $"output was {text.Length} characters");
        var split = text.IndexOf("\n\n[truncated: showing ", StringComparison.Ordinal);
        Assert.True(split > 0);
        using var doc = JsonDocument.Parse(text[..split]);
        Assert.InRange(doc.RootElement.GetArrayLength(), 1, 499);
        Assert.Equal(1, doc.RootElement[0].GetProperty("id").GetInt32());
        Assert.Contains($"showing {doc.RootElement.GetArrayLength()} of 500 items", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Json_after_a_heading_is_trimmed_by_rows_and_keeps_the_heading() {
        var rows = JsonSerializer.Serialize(Enumerable.Range(1, 400).Select(i => new { id = i, note = new string('x', 200) }),
            IndentedOptions);
        var input = "Query returned 400 rows:\n" + rows;

        var text = ApiOutputLimiter.LimitText(input, 15_000);

        Assert.True(text.Length <= 15_000);
        Assert.StartsWith("Query returned 400 rows:\n[", text, StringComparison.Ordinal);
        var json = text["Query returned 400 rows:\n".Length..text.IndexOf("\n\n[truncated:", StringComparison.Ordinal)];
        using var doc = JsonDocument.Parse(json);
        Assert.InRange(doc.RootElement.GetArrayLength(), 1, 399);
    }

    [Fact]
    public void A_cached_list_near_the_limit_stays_valid_json_with_the_cache_notice() {
        var tickets = new JsonArray([.. Enumerable.Range(1, 100).Select(i => (JsonNode)new JsonObject {
            ["id"] = i, ["summary"] = new string('t', 1_400)
        })]);
        var envelope = new JsonObject { ["count"] = 100, ["more_available"] = true, ["tickets"] = tickets };
        var pad = McpToolLimits.MaxResultChars - 20 - envelope.ToJsonString().Length;
        tickets[99]!["summary"] = new string('t', 1_400 + pad);
        var result = new CallToolResult { Content = [new TextContentBlock { Text = envelope.ToJsonString() }] };
        HaloPsaCacheObservation.AppendNotice(result, DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow);
        Assert.True(((TextContentBlock)result.Content[0]).Text.Length > McpToolLimits.MaxResultChars);

        McpToolLimits.LimitText(result);

        var text = ((TextContentBlock)result.Content[0]).Text;
        Assert.True(text.Length <= McpToolLimits.MaxResultChars, $"output was {text.Length} characters");
        var notice = text.IndexOf("\n\n[cache] Served from cache", StringComparison.Ordinal);
        Assert.True(notice > 0);
        using var doc = JsonDocument.Parse(text[..notice]);
        var shown = doc.RootElement.GetProperty("tickets").GetArrayLength();
        Assert.Contains($"Showing {shown} of 100 records", doc.RootElement.GetProperty("truncated").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_second_trim_keeps_the_original_record_total() {
        var envelope = new JsonObject {
            ["truncated"] = "Showing 87 of 500 records to stay under 150000 characters. Ask for a smaller page or narrower filters.",
            ["tickets"] = new JsonArray([.. Enumerable.Range(1, 87).Select(i => (JsonNode)new JsonObject { ["id"] = i, ["summary"] = new string('t', 200) })])
        };

        var text = ApiOutputLimiter.LimitText(envelope.ToJsonString() + "\n\n[cache] Served from cache", 10_000);

        Assert.True(text.Length <= 10_000);
        Assert.Contains("of 500 records", text, StringComparison.Ordinal);
        Assert.EndsWith("[cache] Served from cache", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Rendered_envelopes_leave_room_for_notices() {
        var envelope = new JsonObject {
            ["tickets"] = new JsonArray([.. Enumerable.Range(1, 500).Select(i => (JsonNode)new JsonObject { ["id"] = i, ["summary"] = new string('t', 1_500) })])
        };

        Assert.True(ApiOutputLimiter.Render(envelope, "tickets").Length <= ApiOutputLimiter.MaxChars - ApiOutputLimiter.NoticeReserve);
    }

    [Fact]
    public void Json_objects_followed_by_text_keep_the_text() {
        var json = JsonSerializer.Serialize(new { count = 300, rows = Enumerable.Range(1, 300).Select(i => new { id = i, name = new string('n', 100) }) });

        var text = ApiOutputLimiter.LimitText(json + "\n\nhint: narrow the filters", 8_000);

        Assert.True(text.Length <= 8_000);
        Assert.EndsWith("\n\nhint: narrow the filters", text, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(text[..^"\n\nhint: narrow the filters".Length]);
        Assert.Contains("of 300 records", doc.RootElement.GetProperty("truncated").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(300)]
    public void Tiny_budgets_are_never_exceeded(int maxChars) {
        Assert.True(ApiOutputLimiter.LimitText(new string('a', 1_000), maxChars).Length <= maxChars);
        Assert.True(ApiOutputLimiter.LimitText(JsonSerializer.Serialize(Enumerable.Range(1, 200)), maxChars).Length <= maxChars);
    }

    [Fact]
    public void Text_that_only_looks_like_json_is_cut_with_a_note() {
        var text = ApiOutputLimiter.LimitText("{ not json " + new string('a', 3_000), 1_000);

        Assert.True(text.Length <= 1_000);
        Assert.Contains("[truncated: the result was", text, StringComparison.Ordinal);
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
