using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;

public static class ListStatusesQueryHandler
{
    public static async Task<ListStatusesResult> Handle(
        ListStatusesQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>();
        if (query.Type.HasValue)
        {
            queryParams["type"] = query.Type.Value.ToString(CultureInfo.InvariantCulture);
        }

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, "/api/Status", queryParams, null, cancellationToken).ConfigureAwait(false);
        return new ListStatusesResult(result);
    }
}