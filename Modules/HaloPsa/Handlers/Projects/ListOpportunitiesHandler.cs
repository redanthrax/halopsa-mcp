using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Projects;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Projects;

public static class ListOpportunitiesHandler {
    public static async Task<ListOpportunitiesResult> Handle(
        ListOpportunitiesQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string> {
            ["count"] = Math.Min(query.Count, 100).ToString(CultureInfo.InvariantCulture)
        };

        if (query.ClientId.HasValue) {
            queryParams["client_id"] = query.ClientId.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrEmpty(query.Search)) {
            queryParams["search"] = query.Search;
        }

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.List, "/api/Opportunities", queryParams, [HaloPsaCacheTags.Tickets], cancellationToken).ConfigureAwait(false);
        return new ListOpportunitiesResult(result);
    }
}