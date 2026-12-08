using System.Net;
using System.Text;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Tests.TestDoubles;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class HaloPsaUpstreamErrorLoggingTests : IDisposable {
    private readonly string? _prior = Environment.GetEnvironmentVariable(HaloPsaResponseSanitizer.LogUpstreamErrorsEnv);

    public void Dispose() => Environment.SetEnvironmentVariable(HaloPsaResponseSanitizer.LogUpstreamErrorsEnv, _prior);

    private static async Task<RecordingLoggerFactory> GetTicketAgainst(HttpStatusCode status, string body) {
        var logs = new RecordingLoggerFactory();
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler, logs);

        await Assert.ThrowsAsync<HaloPsaApiException>(() =>
            GetTicketQueryHandler.Handle(new GetTicketQuery(1), fixture.Factory, fixture.ContextAccessor, CancellationToken.None));
        return logs;
    }

    private static string[] Messages(RecordingLoggerFactory logs) =>
        logs.Entries.Where(e => e.Category.EndsWith(nameof(HaloPsaClient), StringComparison.Ordinal)).Select(e => e.Message).ToArray();

    [Fact]
    public async Task Failures_are_logged_by_the_client_without_the_body_by_default() {
        Environment.SetEnvironmentVariable(HaloPsaResponseSanitizer.LogUpstreamErrorsEnv, null);

        var messages = Messages(await GetTicketAgainst(HttpStatusCode.BadRequest, "Please select a ticket type"));

        Assert.Contains(messages, m => m.Contains("GET /api/Tickets/1 failed | status=400", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains("Please select", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Opt_in_logs_a_cleaned_truncated_excerpt_of_4xx_bodies() {
        Environment.SetEnvironmentVariable(HaloPsaResponseSanitizer.LogUpstreamErrorsEnv, "1");
        var body = "Please select a ticket type\r\nforged line " + new string('x', 600);

        var messages = Messages(await GetTicketAgainst(HttpStatusCode.BadRequest, body));

        var rejected = Assert.Single(messages, m => m.Contains("rejected | status=400", StringComparison.Ordinal));
        Assert.Contains("Please select a ticket typeforged line", rejected, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', rejected);
        Assert.EndsWith("…", rejected, StringComparison.Ordinal);
        Assert.True(rejected.Length < 700);
    }

    [Fact]
    public async Task Opt_in_never_logs_5xx_bodies() {
        Environment.SetEnvironmentVariable(HaloPsaResponseSanitizer.LogUpstreamErrorsEnv, "1");

        var messages = Messages(await GetTicketAgainst(HttpStatusCode.InternalServerError, "stack trace with secrets"));

        Assert.DoesNotContain(messages, m => m.Contains("stack trace", StringComparison.Ordinal));
    }
}
