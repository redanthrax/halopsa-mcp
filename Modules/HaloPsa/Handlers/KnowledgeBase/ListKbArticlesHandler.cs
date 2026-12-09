using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.KnowledgeBase;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.KnowledgeBase;

public static class ListKbArticlesHandler {
    public static async Task<ListKbArticlesResult> Handle(
        ListKbArticlesQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>();

        if (!string.IsNullOrEmpty(query.Search)) {
            queryParams["search"] = query.Search;
        }

        var page = await HaloPsaPaging.FetchAsync(
            client, HaloPsaCacheTier.List, "/api/KBArticle", queryParams, query.Count, [HaloPsaCacheTags.Collection("KBArticle")], cancellationToken)
            .ConfigureAwait(false);
        return new ListKbArticlesResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }
}
