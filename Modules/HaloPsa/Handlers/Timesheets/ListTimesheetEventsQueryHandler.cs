using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Timesheets;

public static class ListTimesheetEventsQueryHandler {
    public static async Task<ListTimesheetEventsResult> Handle(
        ListTimesheetEventsQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);

        var queryParams = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(query.StartDate)) {
            queryParams["start_date"] = query.StartDate;
        }

        if (!string.IsNullOrEmpty(query.EndDate)) {
            queryParams["end_date"] = query.EndDate;
        }

        // Without agent_id HaloPSA returns every agent the caller may see, which for an administrator is everyone.
        var agentId = query.AgentId ?? await SignedInAgent.IdAsync(client, cancellationToken).ConfigureAwait(false);
        queryParams["agent_id"] = agentId.ToString(CultureInfo.InvariantCulture);

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.List, "/api/TimesheetEvent", queryParams, [HaloPsaCacheTags.TimesheetEvents], cancellationToken).ConfigureAwait(false);
        return new ListTimesheetEventsResult(result);
    }
}
