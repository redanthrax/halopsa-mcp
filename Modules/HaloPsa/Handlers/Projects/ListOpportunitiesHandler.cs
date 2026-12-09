using System.Globalization;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Projects;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Projects;

public static class ListOpportunitiesHandler {
    public static async Task<ListOpportunitiesResult> Handle(
        ListOpportunitiesQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>();

        if (query.ClientId.HasValue) {
            queryParams["client_id"] = query.ClientId.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrEmpty(query.Search)) {
            queryParams["search"] = query.Search;
        }

        var page = (await HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.List, "/api/Opportunities", queryParams, query.Count, [HaloPsaCacheTags.Tickets], cancellationToken)
            .ConfigureAwait(false))
            .RecheckField("client_id", query.ClientId);
        return new ListOpportunitiesResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
