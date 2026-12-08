using System.Text.Json;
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
        var result = await client.GetAsync<JsonElement>($"/api/Report/{query.Id}", null, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new GetReportDefinitionResult(result);
    }
}