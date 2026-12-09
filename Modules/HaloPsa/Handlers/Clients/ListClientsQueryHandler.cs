using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Clients;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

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
        var queryParams = new Dictionary<string, string>();

        if (!string.IsNullOrEmpty(query.Search))
        {
            queryParams["search"] = query.Search;
        }

        if (query.IncludeInactive)
        {
            queryParams["includeinactive"] = "true";
        }

        var page = await HaloPsaPaging.FetchAsync(
            client, HaloPsaCacheTier.List, "/api/Client", queryParams, query.Count, [HaloPsaCacheTags.Clients], cancellationToken)
            .ConfigureAwait(false);
        return new ListClientsResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
