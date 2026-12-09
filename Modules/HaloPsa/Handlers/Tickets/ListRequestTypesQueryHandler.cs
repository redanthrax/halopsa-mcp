using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class ListRequestTypesQueryHandler
{
    public static async Task<ListRequestTypesResult> Handle(
        ListRequestTypesQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>();
        if (query.VisibleOnly)
        {
            queryParams["visible_only"] = "true";
        }

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, "/api/RequestType", queryParams, [HaloPsaCacheTags.RequestTypes], cancellationToken).ConfigureAwait(false);
        return new ListRequestTypesResult(result);
    }
}