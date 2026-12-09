using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Tests.TestDoubles;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class UpdateTicketCommandHandlerTests {
    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static StubHttpHandler Halo(List<string> paths, Func<HttpRequestMessage, string> respond, Action<string>? posted = null) {
        StubHttpHandler handler = null!;
        handler = new StubHttpHandler {
            Responder = req => {
                paths.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
                if (req.Method == HttpMethod.Post) {
                    posted?.Invoke(handler.LastRequestBody!);
                }
                return Json(respond(req));
            }
        };
        return handler;
    }

    [Fact]
    public async Task Fills_client_and_site_from_the_user() {
        var paths = new List<string>();
        string? body = null;
        var handler = Halo(paths, req => req.RequestUri!.AbsolutePath.EndsWith("/api/Users/5", StringComparison.Ordinal)
            ? """{"id":5,"client_id":12,"site_id":34}"""
            : """{"id":99}""", b => body = b);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 99, Summary: "s", UserId: 5)),
            fixture.Factory,
            fixture.ContextAccessor,
            CancellationToken.None);

        Assert.Equal(["GET /api/Users/5", "POST /api/Tickets", "GET /api/Tickets/99"], paths);
        var ticket = JsonElement.Parse(body!)[0];
        Assert.Equal(12, ticket.GetProperty("client_id").GetInt32());
        Assert.Equal(34, ticket.GetProperty("site_id").GetInt32());
        Assert.Equal(5, ticket.GetProperty("user_id").GetInt32());
    }

    [Fact]
    public async Task Keeps_explicit_ids_when_the_user_has_none() {
        string? body = null;
        var handler = Halo([], req => req.Method == HttpMethod.Get ? """{"id":5}""" : "[]", b => body = b);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 99, Summary: "s", ClientId: 7, SiteId: 8, UserId: 5)),
            fixture.Factory,
            fixture.ContextAccessor,
            CancellationToken.None);

        var ticket = JsonElement.Parse(body!)[0];
        Assert.Equal(7, ticket.GetProperty("client_id").GetInt32());
        Assert.Equal(8, ticket.GetProperty("site_id").GetInt32());
    }

    [Fact]
    public async Task Skips_the_user_lookup_without_a_user_id_and_sends_only_given_fields() {
        var paths = new List<string>();
        string? body = null;
        var handler = Halo(paths, _ => """{"id":99}""", b => body = b);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 99, Impact: 2)),
            fixture.Factory,
            fixture.ContextAccessor,
            CancellationToken.None);

        Assert.Equal(["POST /api/Tickets", "GET /api/Tickets/99"], paths);
        var ticket = JsonElement.Parse(body!)[0];
        Assert.Equal(["id", "impact"], ticket.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Reports_fields_the_saved_ticket_does_not_match() {
        var handler = Halo([], req => req.Method == HttpMethod.Get
            ? """{"id":99,"category_1":"Software","impact":2,"summary":"New title"}"""
            : "[]");
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var result = await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 99, Summary: "new title", Category1: "Hardware", Impact: 3)),
            fixture.Factory,
            fixture.ContextAccessor,
            CancellationToken.None);

        Assert.Equal(["category_1", "impact"], result.NotApplied.Select(m => m.Field).Order(StringComparer.Ordinal));
        var category = result.NotApplied.Single(m => m.Field == "category_1");
        Assert.Equal("Hardware", category.Requested);
        Assert.Equal("Software", category.Actual);
    }
}
