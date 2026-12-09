using System.Net;
using System.Text;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Tests.TestDoubles;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class HaloPsaClientErrorMessageTests {
    private static string? Message(string body, HttpStatusCode status = HttpStatusCode.BadRequest) =>
        HaloPsaResponseSanitizer.ClientErrorMessage(status, body);

    [Fact]
    public void Takes_only_the_message_of_a_serialized_exception() {
        var body = """{"ClassName":"System.Exception","Message":"Resolution Category is mandatory\n","StackTraceString":"   at Halo.Actions.Save()","Data":{"x":"y"}}""";

        Assert.Equal("Resolution Category is mandatory", Message(body));
    }

    [Fact]
    public void Uses_a_short_plain_text_or_json_string_body() {
        Assert.Equal("Ticket not found.", Message("Ticket not found."));
        Assert.Equal("An Outcome must be entered for this Action", Message("\"An Outcome must be entered for this Action\""));
    }

    [Theory]
    [InlineData("<html><head><title>Bad Request</title></head><body>oops</body></html>")]
    [InlineData("<!DOCTYPE html><p>blocked</p>")]
    [InlineData("""{"errors":{"summary":["required"]}}""")]
    [InlineData("""[{"Message":"x"}]""")]
    public void Ignores_html_and_json_without_a_message(string body) => Assert.Null(Message(body));

    [Theory]
    [InlineData("")]
    [InlineData("<html><body>Forbidden</body></html>")]
    public void A_403_without_a_message_says_it_is_a_permission_issue(string body) =>
        Assert.Equal(
            "GET /api/Opportunities failed (403): your HaloPSA account isn't allowed to do this (check the agent's role or the API application's permissions).",
            HaloPsaResponseSanitizer.ApiException("GET /api/Opportunities", HttpStatusCode.Forbidden, body).Message);

    [Fact]
    public async Task A_403_from_HaloPsa_reaches_the_tool_as_a_permission_error() {
        var handler = new StubHttpHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") } };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);

        var ex = await Assert.ThrowsAsync<HaloPsaApiException>(() => client.GetAsync<System.Text.Json.JsonElement>("/api/Opportunities"));

        Assert.EndsWith("failed (403): " + HaloPsaResponseSanitizer.ForbiddenReason, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Permission_probes_ask_for_one_row_and_cover_sales_quotes_projects_timesheets_and_feedback() {
        var handler = new StubHttpHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);

        var status = await client.ProbeAsync("/api/Feedback");

        Assert.Equal(403, status);
        Assert.Contains("pageinate=true", handler.LastRequest!.RequestUri!.Query, StringComparison.Ordinal);
        Assert.Contains("page_size=1", handler.LastRequest.RequestUri.Query, StringComparison.Ordinal);
        var endpoints = Modules.Mcp.HaloPsaMcpTools.PermissionProbes.Select(p => p.Endpoint).ToList();
        Assert.Subset(endpoints.ToHashSet(), new HashSet<string> { "/api/Opportunities", "/api/Quotation", "/api/Projects", "/api/TimesheetEvent", "/api/Feedback" });
    }

    [Fact]
    public void A_403_with_a_message_keeps_HaloPsas_reason() =>
        Assert.Equal("GET /api/Quotation failed (403): You do not have access to Quotes",
            HaloPsaResponseSanitizer.ApiException("GET /api/Quotation", HttpStatusCode.Forbidden, "You do not have access to Quotes").Message);

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    public void Never_surfaces_server_error_bodies(HttpStatusCode status) =>
        Assert.Null(Message("""{"Message":"SqlException: connection string Server=db;Password=hunter2"}""", status));

    [Fact]
    public void Redacts_secret_like_values_and_tokens() {
        var message = Message("""{"Message":"Rejected password=hunter2 for client_secret: abc123 with Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig"}""");

        Assert.NotNull(message);
        Assert.DoesNotContain("hunter2", message, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", message, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJ", message, StringComparison.Ordinal);
        Assert.Contains("[redacted]", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Drops_a_plain_text_stack_trace_and_caps_the_length() {
        Assert.Equal("Invalid site", Message("Invalid site\n   at Halo.Sites.Load()\n   at Halo.Api.Run()"));
        var capped = Message(string.Join(' ', Enumerable.Repeat("word", 200)))!;
        Assert.True(capped.Length <= HaloPsaResponseSanitizer.MaxClientErrorChars + 1);
        Assert.EndsWith("…", capped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_errors_carry_the_message_in_the_exception() {
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.BadRequest) {
                Content = new StringContent("""{"ClassName":"System.Exception","Message":"Resolution Category is mandatory\n"}""", Encoding.UTF8, "application/json")
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);

        var ex = await Assert.ThrowsAsync<HaloPsaApiException>(() => client.PostAsync<object>("/api/Actions", new object[] { new { } }));

        Assert.Equal("POST /api/Actions failed (400): Resolution Category is mandatory", ex.Message);
    }
}
