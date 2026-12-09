using System.Globalization;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Contracts;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Contracts;

public static class ListContractsHandler {
    public static async Task<ListContractsResult> Handle(
        ListContractsQuery query,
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
                client, HaloPsaCacheTier.List, "/api/ClientContract", queryParams, query.Count, [HaloPsaCacheTags.Collection("ClientContract")], cancellationToken)
            .ConfigureAwait(false))
            .RecheckField("client_id", query.ClientId);
        return new ListContractsResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
