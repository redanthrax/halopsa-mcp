using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Services;
using Xunit;

namespace HaloPsaMcp.Tests;

public class ApiEndpointGuardTests {
    [Theory]
    [InlineData("/api/Tickets")]
    [InlineData("/api/Agent/me")]
    [InlineData("/api/Tickets/")]
    [InlineData("/api/Tickets?search=a//b/./c")]
    [InlineData("/api/Lookup/a%20b?search=%41%2F")]
    [InlineData("/api/Invoice/123?includedetails=true")]
    public void ValidatePath_accepts_api_paths(string endpoint) {
        ApiEndpointGuard.ValidatePath(endpoint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("api/Tickets")]
    [InlineData("/admin/users")]
    [InlineData("https://evil.example/api/Tickets")]
    [InlineData("/api/../etc/passwd")]
    [InlineData("/api/Tickets#frag")]
    [InlineData("/api/Tickets\\1")]
    [InlineData("/api/Tickets 1")]
    [InlineData("/api/%52eport")]
    [InlineData("/api/Tickets/1%2FView")]
    [InlineData("/api/Tickets/%2e%2e/Report")]
    [InlineData("/api/Users/.")]
    [InlineData("/api/Users/./me")]
    [InlineData("/api//Report")]
    [InlineData("/api/Users//")]
    public void ValidatePath_rejects_unsafe_paths(string endpoint) {
        Assert.Throws<ToolInputException>(() => ApiEndpointGuard.ValidatePath(endpoint));
    }

    [Theory]
    [InlineData("/api/Report", "POST")]
    [InlineData("/api/report?x=1", "delete")]
    [InlineData("/api/ReportData/5", "POST")]
    public void RejectReportWrite_refuses_writes_to_report_endpoints(string endpoint, string method) {
        var ex = Assert.Throws<ToolInputException>(() => ApiEndpointGuard.RejectReportWrite(endpoint, method));
        Assert.Contains("halopsa_query", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectReportWrite_allows_listing_reports() {
        ApiEndpointGuard.RejectReportWrite("/api/Report?count=10", "GET");
    }

    [Theory]
    [InlineData("""[{"_loadreportonly":true,"sql":"SELECT 1 UPDATE FAULTS SET Status=9"}]""")]
    [InlineData("""{"outer":{"customSql":"DROP TABLE faults"}}""")]
    public void CheckSql_runs_the_sql_guard_over_sql_at_any_depth(string body) {
        var ex = Assert.Throws<ToolInputException>(() => ApiEndpointGuard.CheckSql(JsonNode.Parse(body)));
        Assert.StartsWith("SQL in body rejected by guard", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CheckSql_accepts_safe_sql_and_ignores_non_string_values() {
        ApiEndpointGuard.CheckSql(JsonNode.Parse("""{"sql":"SELECT TOP 1 Faultid FROM FAULTS","sqlid":5,"usesql":true}"""));
        ApiEndpointGuard.CheckSql(null);
    }
}
