using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Services;
using Xunit;

namespace HaloPsaMcp.Tests;

public class QueryRowValuesTests {
    private static Dictionary<string, object> Row(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object>>(json)!;

    [Fact]
    public void Reads_values_deserialized_as_JsonElement() {
        var row = Row("""{"client_id":12,"charge_hours":3.75,"client_name":"Acme","count":"7"}""");

        Assert.Equal(12, row.GetInt32("client_id"));
        Assert.Equal(3.75, row.GetDouble("charge_hours"));
        Assert.Equal("Acme", row.GetString("client_name"));
        Assert.Equal(7, row.GetInt32("count"));
    }

    [Fact]
    public void Missing_or_null_values_default() {
        var row = Row("""{"client_id":null,"client_name":null}""");

        Assert.Equal(0, row.GetInt32("client_id"));
        Assert.Equal(0, row.GetDouble("absent"));
        Assert.Equal("", row.GetString("client_name"));
        Assert.Equal("", row.GetString("absent"));
    }

    [Fact]
    public void Reads_plain_clr_values() {
        var row = new Dictionary<string, object> { ["id"] = 5L, ["hours"] = 1.5m, ["name"] = "x" };

        Assert.Equal(5, row.GetInt32("id"));
        Assert.Equal(1.5, row.GetDouble("hours"));
        Assert.Equal("x", row.GetString("name"));
    }
}
