using System.Text.Json;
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
        var client = factory.CreateClientOrThrow(contextAccessor.HttpContext);
        var result = await client.PostAsync<JsonElement>("/api/Tickets", query.Request, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new CreateTicketResult(Data: result);
    }
}