using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Clients;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Clients;

public static class GetClientQueryHandler
{
    public static async Task<GetClientResult> Handle(
        GetClientQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken)
    {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/Client/{query.Id}", null, [HaloPsaCacheTags.Client(query.Id)], cancellationToken).ConfigureAwait(false);
        return new GetClientResult(result);
    }
}