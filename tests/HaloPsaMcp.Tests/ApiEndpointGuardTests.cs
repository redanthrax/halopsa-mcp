using HaloPsaMcp.Modules.HaloPsa.Services;
using Xunit;

namespace HaloPsaMcp.Tests;

public class ApiEndpointGuardTests {
    [Theory]
    [InlineData("/api/Tickets", "GET")]
    [InlineData("/api/Agent/me", "POST")]
    [InlineData("/api/Invoice/123", "PUT")]
    public void Validate_accepts_allowed_paths(string endpoint, string method) {
        ApiEndpointGuard.Validate(endpoint, method);
    }

    [Theory]
    [InlineData("/admin/users", "GET")]
    [InlineData("https://evil.example/api/Tickets", "GET")]
    [InlineData("/api/../etc/passwd", "GET")]
    [InlineData("/api/Tickets", "DELETE")]
    public void Validate_rejects_unsafe_paths(string endpoint, string method) {
        Assert.ThrowsAny<ArgumentException>(() => ApiEndpointGuard.Validate(endpoint, method));
    }

    [Theory]
    [InlineData("/api/Report", "POST")]
    [InlineData("/api/report?x=1", "PUT")]
    [InlineData("/api/ReportData/5", "POST")]
    public void Validate_rejects_writes_to_report_endpoints(string endpoint, string method) {
        var ex = Assert.Throws<ToolInputException>(() => ApiEndpointGuard.Validate(endpoint, method));
        Assert.Contains("halopsa_query", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_allows_listing_reports() {
        ApiEndpointGuard.Validate("/api/Report?count=10", "GET");
    }

    [Theory]
    [InlineData("""[{"_loadreportonly":true,"sql":"SELECT 1 UPDATE FAULTS SET Status=9"}]""")]
    [InlineData("""{"outer":{"customSql":"DROP TABLE faults"}}""")]
    public void Validate_runs_the_sql_guard_over_sql_in_the_body(string body) {
        var ex = Assert.Throws<ToolInputException>(() => ApiEndpointGuard.Validate("/api/SomethingElse", "POST", body));
        Assert.StartsWith("SQL in body rejected by guard", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_accepts_a_body_with_safe_sql_and_rejects_invalid_json() {
        ApiEndpointGuard.Validate("/api/SomethingElse", "POST", """{"sql":"SELECT TOP 1 Faultid FROM FAULTS"}""");
        Assert.Throws<ToolInputException>(() => ApiEndpointGuard.Validate("/api/Tickets", "POST", "{not json"));
    }
}
