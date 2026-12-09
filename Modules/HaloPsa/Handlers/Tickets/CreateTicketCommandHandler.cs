using System.Net;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class CreateTicketCommandHandler
{
    public static async Task<CreateTicketResult> Handle(
        CreateTicketCommand query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        JsonElement result;
        try {
            result = await client.PostAsync<JsonElement>("/api/Tickets", new[] { query.Request }, cancellationToken: cancellationToken).ConfigureAwait(false);
        } catch (HaloPsaApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest) {
            throw new HaloPsaApiException(
                ex.Message + " The ticket type may need fields that weren't sent: halopsa_get_ticket_type lists its mandatory fields.",
                HttpStatusCode.BadRequest);
        } finally {
            await client.InvalidateCacheAsync([HaloPsaCacheTags.Tickets], cancellationToken).ConfigureAwait(false);
        }
        return new CreateTicketResult(result, TicketFieldCheck.Compare(query.Request, result));
    }
}
