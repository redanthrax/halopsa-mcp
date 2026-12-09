using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Agents;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Agents;

public static class ListAgentsQueryHandler
{
    public static async Task<ListAgentsResult> Handle(
        ListAgentsQuery query,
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

        var page = await HaloPsaPaging.FetchAsync(
            client, HaloPsaCacheTier.Reference, "/api/Agent", queryParams, query.Count, [HaloPsaCacheTags.Collection("Agent")], cancellationToken)
            .ConfigureAwait(false);
        return new ListAgentsResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
