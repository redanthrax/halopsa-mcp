using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Reports;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Reports;

public static class GetReportDefinitionHandler {
    public static async Task<GetReportDefinitionResult> Handle(
        GetReportDefinitionQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/Report/{query.Id}", null, [HaloPsaCacheTags.Entity("Report", query.Id)], cancellationToken).ConfigureAwait(false);
        return new GetReportDefinitionResult(result);
    }
}