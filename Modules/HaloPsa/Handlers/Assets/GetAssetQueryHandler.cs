using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Assets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Assets;

public static class GetAssetQueryHandler
{
    public static async Task<GetAssetResult> Handle(
        GetAssetQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/Asset/{query.Id}", null, [HaloPsaCacheTags.Asset(query.Id)], cancellationToken).ConfigureAwait(false);
        return new GetAssetResult(result);
    }
}