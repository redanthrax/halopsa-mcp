using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class UpdateTicketCommandHandler {
    public static async Task<UpdateTicketResult> Handle(
        UpdateTicketCommand query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        return await ApplyAsync(client, query, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<UpdateTicketResult> ApplyAsync(HaloPsaClient client, UpdateTicketCommand query, CancellationToken cancellationToken) {
        var request = query.Request;

        if (request.UserId is int userId) {
            var user = await client.GetAsync<JsonElement>($"/api/Users/{userId}", cancellationToken: cancellationToken).ConfigureAwait(false);
            if (TryGetInt(user, "client_id") is int clientId) {
                request = request with { ClientId = clientId };
            }
            if (TryGetInt(user, "site_id") is int siteId) {
                request = request with { SiteId = siteId };
            }
        }

        var payload = new[] { request };
        _ = await client.PostAsync<JsonElement>("/api/Tickets", payload, cancellationToken: cancellationToken).ConfigureAwait(false);
        await client.InvalidateCacheAsync(
            [HaloPsaCacheTags.Ticket(request.Id), HaloPsaCacheTags.Tickets], cancellationToken).ConfigureAwait(false);
        var saved = await client.GetAsync<JsonElement>($"/api/Tickets/{request.Id}", cancellationToken: cancellationToken).ConfigureAwait(false);
        return new UpdateTicketResult(Data: saved, NotApplied: TicketFieldCheck.Compare(request, saved));
    }

    private static int? TryGetInt(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
        && number > 0
            ? number
            : null;
}
