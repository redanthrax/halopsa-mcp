using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Timesheets;

public static class CreateTimesheetCommandHandler {
    public static async Task<CreateTimesheetResult> Handle(
        CreateTimesheetCommand query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);

        var entry = new Dictionary<string, object> {
            ["date"] = query.Date,
            ["agent_id"] = query.AgentId
        };
        if (query.StartTime != null) {
            entry["start_time"] = query.StartTime;
        }

        if (query.EndTime != null) {
            entry["end_time"] = query.EndTime;
        }

        var payload = new[] { entry };
        var queryParams = new Dictionary<string, string> {
            ["utcoffset"] = query.UtcOffset.ToString(CultureInfo.InvariantCulture)
        };
        var result = await client.PostAsync<JsonElement>("/api/Timesheet", payload, queryParams, cancellationToken: cancellationToken).ConfigureAwait(false);
        await client.InvalidateCacheAsync([HaloPsaCacheTags.Timesheets, HaloPsaCacheTags.Resource(HaloPsaCacheTags.TimesheetEventArea)], cancellationToken).ConfigureAwait(false);
        return new CreateTimesheetResult(result);
    }
}
