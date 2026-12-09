using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Clients;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Clients;

public static class ListClientsQueryHandler
{
    public static async Task<ListClientsResult> Handle(
        ListClientsQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>
        {
            ["count"] = Math.Min(query.Count, 100).ToString(CultureInfo.InvariantCulture)
        };

        if (!string.IsNullOrEmpty(query.Search))
        {
            queryParams["search"] = query.Search;
        }

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.List, "/api/Client", queryParams, [HaloPsaCacheTags.Clients], cancellationToken).ConfigureAwait(false);
        return new ListClientsResult(result);
    }
}