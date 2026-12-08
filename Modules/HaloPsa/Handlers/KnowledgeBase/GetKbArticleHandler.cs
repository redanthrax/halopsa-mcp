using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Queries.KnowledgeBase;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.KnowledgeBase;

public static class GetKbArticleHandler {
    public static async Task<GetKbArticleResult> Handle(
        GetKbArticleQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = factory.CreateClientOrThrow(contextAccessor.HttpContext);
        var result = await client.GetAsync<JsonElement>($"/api/KBArticle/{query.Id}", null, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new GetKbArticleResult(result);
    }
}