using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Reports;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Reports;

public static class ListReportsHandler {
    public static async Task<ListReportsResult> Handle(
        ListReportsQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>();

        if (!string.IsNullOrEmpty(query.Search)) {
            queryParams["search"] = query.Search;
        }

        var page = await HaloPsaPaging.FetchAsync(
            client, HaloPsaCacheTier.List, "/api/Report", queryParams, query.Count, [HaloPsaCacheTags.Collection("Report")], cancellationToken)
            .ConfigureAwait(false);
        return new ListReportsResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
