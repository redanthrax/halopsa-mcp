using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;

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
        var result = await client.PostAsync<JsonElement>("/api/Tickets", new[] { query.Request }, cancellationToken: cancellationToken).ConfigureAwait(false);
        await client.InvalidateCacheAsync([HaloPsaCacheTags.Tickets], cancellationToken).ConfigureAwait(false);
        return new CreateTicketResult(Data: result);
    }
}