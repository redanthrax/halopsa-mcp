using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Sites;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Sites;

public static class ListSitesHandler {
    public static async Task<ListSitesResult> Handle(
        ListSitesQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string> {
            ["client_id"] = query.ClientId.ToString(CultureInfo.InvariantCulture),
            ["count"] = Math.Min(query.Count, 100).ToString(CultureInfo.InvariantCulture)
        };

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, "/api/Site", queryParams, [HaloPsaCacheTags.Sites], cancellationToken).ConfigureAwait(false);
        return new ListSitesResult(result);
    }
}