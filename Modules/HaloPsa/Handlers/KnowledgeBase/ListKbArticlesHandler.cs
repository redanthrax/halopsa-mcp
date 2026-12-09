using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.KnowledgeBase;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.KnowledgeBase;

public static class ListKbArticlesHandler {
    public static async Task<ListKbArticlesResult> Handle(
        ListKbArticlesQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string> {
            ["count"] = Math.Min(query.Count, 100).ToString(CultureInfo.InvariantCulture)
        };

        if (!string.IsNullOrEmpty(query.Search)) {
            queryParams["search"] = query.Search;
        }

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.List, "/api/KBArticle", queryParams, [HaloPsaCacheTags.Collection("KBArticle")], cancellationToken).ConfigureAwait(false);
        return new ListKbArticlesResult(result);
    }
}