using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Mcp;
using Xunit;

namespace HaloPsaMcp.Tests;

public class ToolRenderingTests {
    private static readonly CompositeFormat Warning = CompositeFormat.Parse("big ({0:F1}KB)");

    [Fact]
    public void TrimmedJson_unwraps_the_collection_and_keeps_only_allowed_fields() {
        var payload = JsonElement.Parse("""{"record_count":2,"tickets":[{"id":1,"summary":"a","secret":"x"},{"id":2,"summary":"b"}]}""");

        var json = HaloPsaMcpTools.TrimmedJson(payload, ["tickets", "items"], ["id", "summary"]);

        var rows = JsonElement.Parse(json);
        Assert.Equal(JsonValueKind.Array, rows.ValueKind);
        Assert.Equal(2, rows.GetArrayLength());
        Assert.False(rows[0].TryGetProperty("secret", out _));
        Assert.Equal("a", rows[0].GetProperty("summary").GetString());
    }

    [Fact]
    public void WithSizeWarning_leaves_small_responses_alone() =>
        Assert.Equal("[]", HaloPsaMcpTools.WithSizeWarning("[]", Warning));

    [Fact]
    public void WithSizeWarning_appends_the_warning_past_the_threshold() {
        var json = new string('x', 2048);

        var result = HaloPsaMcpTools.WithSizeWarning(json, Warning, thresholdKb: 1);

        Assert.Equal(json + "\n\nbig (2.0KB)", result);
    }

    [Theory]
    [InlineData("""[{"id":24192,"summary":"Printer down","status_id":1}]""")]
    [InlineData("""{"id":24192,"summary":"Printer down","status_id":1}""")]
    public void Create_ticket_response_reports_the_new_ticket_id(string haloResponse) {
        var json = JsonElement.Parse(HaloPsaMcpTools.FormatCreateTicketResponse(JsonElement.Parse(haloResponse)));

        Assert.Equal(24192, json.GetProperty("ticket_id").GetInt32());
        Assert.Equal("Ticket #24192 created successfully", json.GetProperty("message").GetString());
    }

    [Fact]
    public void Outcome_summaries_keep_the_outcome_name() {
        var payload = JsonElement.Parse("""[{"id":87,"outcome":"Close Ticket","buttonname":"Close Ticket","colour":"","fields":[{"id":1}]}]""");

        var json = JsonElement.Parse(HaloPsaMcpTools.TrimmedJson(payload, ["outcomes"], HaloPsaMcpConstants.OutcomeSummaryFields));

        Assert.Equal("Close Ticket", json[0].GetProperty("outcome").GetString());
        Assert.False(json[0].TryGetProperty("fields", out _));
    }
}
