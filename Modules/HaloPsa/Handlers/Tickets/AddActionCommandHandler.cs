using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class AddActionCommandHandler
{
    public static async Task<AddActionResult> Handle(
        AddActionCommand query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var payload = new[] { query.Request };
        var result = await client.PostAsync<JsonElement>("/api/Actions", payload, cancellationToken: cancellationToken).ConfigureAwait(false);
        await client.InvalidateCacheAsync(
            [HaloPsaCacheTags.Ticket(query.Request.TicketId), HaloPsaCacheTags.Tickets, HaloPsaCacheTags.Timesheets],
            cancellationToken).ConfigureAwait(false);
        return new AddActionResult(Data: result);
    }
}