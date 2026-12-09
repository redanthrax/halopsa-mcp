using System.Globalization;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Users;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Users;

public static class ListUsersHandler {
    public static async Task<ListUsersResult> Handle(
        ListUsersQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>();

        if (query.ClientId.HasValue) {
            queryParams["client_id"] = query.ClientId.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (query.SiteId.HasValue) {
            queryParams["site_id"] = query.SiteId.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (query.IncludeInactive) {
            queryParams["includeinactive"] = "true";
        }

        if (!string.IsNullOrEmpty(query.Search)) {
            queryParams["search"] = query.Search;
        }

        var page = (await HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.List, "/api/Users", queryParams, query.Count, [HaloPsaCacheTags.Users], cancellationToken)
            .ConfigureAwait(false))
            .RecheckField("client_id", query.ClientId)
            .RecheckField("site_id", query.SiteId);
        return new ListUsersResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
