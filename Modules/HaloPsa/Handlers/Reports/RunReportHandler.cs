using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Reports;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Reports;

public static class RunReportHandler {
    public static async Task<RunReportResult> Handle(
        RunReportQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var bodyObj = new Dictionary<string, object> { ["id"] = query.Id };

        if (!string.IsNullOrEmpty(query.Parameters)) {
            var paramObj = JsonSerializer.Deserialize<Dictionary<string, object>>(query.Parameters);
            if (paramObj != null) {
                bodyObj["parameters"] = paramObj;
            }
        }

        var result = await client.CachedAsync(
            HaloPsaCacheTier.List, "POST /api/Report/run", JsonSerializer.Serialize(bodyObj), [HaloPsaCacheTags.Sql],
            ct => client.PostAsync<JsonElement>("/api/Report/run", bodyObj, cancellationToken: ct), cancellationToken).ConfigureAwait(false);
        return new RunReportResult(result);
    }
}