using System.Globalization;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Sites;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Sites;

public static class ListSitesHandler {
    public static async Task<ListSitesResult> Handle(
        ListSitesQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string> {
            ["client_id"] = query.ClientId.ToString(CultureInfo.InvariantCulture)
        };

        var page = (await HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.Reference, "/api/Site", queryParams, query.Count, [HaloPsaCacheTags.Sites], cancellationToken)
            .ConfigureAwait(false))
            .RecheckField("client_id", query.ClientId);
        return new ListSitesResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
