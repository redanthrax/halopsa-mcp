using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Timesheets;

public static class GetTimesheetQueryHandler {
    public static async Task<GetTimesheetResult> Handle(
        GetTimesheetQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>();
        if (query is { Id: 0, AgentId: null }) {
            query = query with { AgentId = await SignedInAgent.IdAsync(client, cancellationToken).ConfigureAwait(false) };
        }
        if (query.AgentId.HasValue) {
            queryParams["agent_id"] = query.AgentId.Value.ToString(CultureInfo.InvariantCulture);
        }
        if (!string.IsNullOrEmpty(query.Date)) {
            queryParams["date"] = query.Date;
        }
        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity,
            $"/api/Timesheet/{query.Id}",
            queryParams.Count > 0 ? queryParams : null, [HaloPsaCacheTags.Timesheets], cancellationToken).ConfigureAwait(false);
        return new GetTimesheetResult(result);
    }
}
