using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class GetTicketQueryHandler
{
    public static async Task<GetTicketResult> Handle(
        GetTicketQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/Tickets/{query.Id}", null, [HaloPsaCacheTags.Ticket(query.Id)], cancellationToken).ConfigureAwait(false);
        return new GetTicketResult(result);
    }
}