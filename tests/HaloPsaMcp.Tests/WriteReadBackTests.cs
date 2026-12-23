using System.Text.Json;
using HaloPsaMcp.Modules.Mcp;
using Xunit;

namespace HaloPsaMcp.Tests;

public class WriteReadBackTests {
    private static WriteReadBack Compare(string sent, string actual) =>
        WriteReadBack.Compare(JsonElement.Parse(sent), JsonElement.Parse(actual));

    [Theory]
    [InlineData("""{"inactive":true}""", """{"inactive":true}""")]
    [InlineData("""{"complete_status":1}""", """{"complete_status":true}""")]
    [InlineData("""{"client_id":10}""", """{"client_id":10.0}""")]
    [InlineData("""{"start_date":"2026-12-14T16:00:00Z"}""", """{"start_date":"2026-12-14T16:00:00.0000000"}""")]
    [InlineData("""{"notes":"Line one\nLine two"}""", """{"notes":"<p>Line one</p><p>Line two</p>"}""")]
    [InlineData("""{"delivery_address":{"line1":"1 Main St"}}""", """{"delivery_address":{"id":3,"line1":"1 Main St"}}""")]
    public void Equivalent_values_count_as_applied(string sent, string actual) {
        var result = Compare(sent, actual);

        Assert.Equal(1, result.Checked);
        Assert.False(result.HasMismatch);
    }

    [Theory]
    [InlineData("""{"name":"New"}""", """{"name":"Old"}""", "name")]
    [InlineData("""{"inactive":true}""", """{"inactive":false}""", "inactive")]
    [InlineData("""{"sla_id":2}""", """{"sla_id":null}""", "sla_id")]
    [InlineData("""{"delivery_address":{"postcode":"98101"}}""", """{"delivery_address":{"postcode":""}}""", "delivery_address.postcode")]
    public void Values_HaloPSA_did_not_keep_are_listed(string sent, string actual, string field) =>
        Assert.Equal(field, Assert.Single(Compare(sent, actual).NotApplied)["field"]!.GetValue<string>());

    [Fact]
    public void Lines_are_compared_one_by_one() {
        const string sent = """{"lines":[{"name":"Laptop","quantity":2},{"name":"Dock","quantity":1}]}""";

        Assert.False(Compare(sent, """{"lines":[{"id":1,"name":"Laptop","quantity":2.0},{"id":2,"name":"Dock","quantity":1.0}]}""").HasMismatch);
        Assert.Equal("lines[1].quantity", Assert.Single(
            Compare(sent, """{"lines":[{"name":"Laptop","quantity":2},{"name":"Dock","quantity":0}]}""").NotApplied)["field"]!.GetValue<string>());
        Assert.Equal("lines.count", Assert.Single(
            Compare(sent, """{"lines":[{"name":"Laptop","quantity":2}]}""").NotApplied)["field"]!.GetValue<string>());
    }

    [Fact]
    public void Fields_missing_from_the_record_are_not_reported_as_mismatches() {
        var result = Compare("""{"tag_string":"vpn","newclient_sitename":"Main"}""", """{"id":1}""");

        Assert.False(result.HasMismatch);
        Assert.Equal(["tag_string"], result.NotReported);
    }
}
