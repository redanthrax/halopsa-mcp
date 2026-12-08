using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class AddActionCommandHandler
{
    public static async Task<AddActionResult> Handle(
        AddActionCommand query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor)
    {
        var client = factory.CreateClientOrThrow(contextAccessor.HttpContext);
        var payload = new[] { query.Request };
        var result = await client.PostAsync<JsonElement>("/api/Actions", payload).ConfigureAwait(false);
        return new AddActionResult(Data: result);
    }
}