using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Tests.TestDoubles;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("TokenStoreRuntime")]
public class UpdateTicketCommandHandlerTests {
    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Fills_client_and_site_from_the_user() {
        var paths = new List<string>();
        var handler = new StubHttpHandler {
            Responder = req => {
                paths.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
                return req.RequestUri!.AbsolutePath.EndsWith("/api/Users/5", StringComparison.Ordinal)
                    ? Json("""{"id":5,"client_id":12,"site_id":34}""")
                    : Json("""[{"id":99}]""");
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 99, Summary: "s", UserId: 5)),
            fixture.Factory,
            fixture.ContextAccessor,
            CancellationToken.None);

        Assert.Equal(["GET /api/Users/5", "POST /api/Tickets"], paths);
        var ticket = JsonElement.Parse(handler.LastRequestBody!)[0];
        Assert.Equal(12, ticket.GetProperty("client_id").GetInt32());
        Assert.Equal(34, ticket.GetProperty("site_id").GetInt32());
        Assert.Equal(5, ticket.GetProperty("user_id").GetInt32());
    }

    [Fact]
    public async Task Keeps_explicit_ids_when_the_user_has_none() {
        var handler = new StubHttpHandler {
            Responder = req => req.Method == HttpMethod.Get ? Json("""{"id":5}""") : Json("[]")
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 99, Summary: "s", ClientId: 7, SiteId: 8, UserId: 5)),
            fixture.Factory,
            fixture.ContextAccessor,
            CancellationToken.None);

        var ticket = JsonElement.Parse(handler.LastRequestBody!)[0];
        Assert.Equal(7, ticket.GetProperty("client_id").GetInt32());
        Assert.Equal(8, ticket.GetProperty("site_id").GetInt32());
    }

    [Fact]
    public async Task Skips_the_user_lookup_without_a_user_id() {
        var paths = new List<string>();
        var handler = new StubHttpHandler {
            Responder = req => {
                paths.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
                return Json("[]");
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 99, Summary: "s")),
            fixture.Factory,
            fixture.ContextAccessor,
            CancellationToken.None);

        Assert.Equal(["POST /api/Tickets"], paths);
    }
}
