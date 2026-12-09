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

        if (query.AgentId.HasValue) {
            queryParams["agent_id"] = query.AgentId.Value.ToString(CultureInfo.InvariantCulture);
        }

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.List, "/api/TimesheetEvent", queryParams, [HaloPsaCacheTags.TimesheetEvents], cancellationToken).ConfigureAwait(false);
        return new ListTimesheetEventsResult(result);
    }
}
