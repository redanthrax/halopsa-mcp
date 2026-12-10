using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Timesheets;

public static class UpdateTimesheetCommandHandler {
    public static async Task<UpdateTimesheetResult> Handle(
        UpdateTimesheetCommand query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);

        var queryParams = new Dictionary<string, string> {
            ["utcoffset"] = query.UtcOffset.ToString(CultureInfo.InvariantCulture)
        };
        var current = await client.GetAsync<JsonElement>($"/api/Timesheet/{query.Id}", queryParams, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (current.TryGetProperty("id", out var idProp) && idProp.GetInt32() == 0) {
            return new UpdateTimesheetResult(Exists: false);
        }

        var doc = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(current.GetRawText()) ?? [];

        if (query.StartTime != null) {
            doc["start_time"] = JsonSerializer.Deserialize<JsonElement>($"\"{query.StartTime}\"");
        }

        if (query.EndTime != null) {
            doc["end_time"] = JsonSerializer.Deserialize<JsonElement>($"\"{query.EndTime}\"");
        }

        if (query.SubmitApproval) {
            doc["_submitapproval"] = JsonSerializer.Deserialize<JsonElement>("true");
        }

        if (query.Approve) {
            doc["_approve"] = JsonSerializer.Deserialize<JsonElement>("true");
        }

        if (query.Reject) {
            doc["_reject"] = JsonSerializer.Deserialize<JsonElement>("true");
        }

        if (query.RevertApproval) {
            doc["_revertapproval"] = JsonSerializer.Deserialize<JsonElement>("true");
        }

        var payload = new[] { doc };
        await client.PostAsync<JsonElement>("/api/Timesheet", payload, queryParams, cancellationToken: cancellationToken).ConfigureAwait(false);

        await client.InvalidateCacheAsync([HaloPsaCacheTags.Timesheets, HaloPsaCacheTags.Resource(HaloPsaCacheTags.TimesheetEventArea)], cancellationToken).ConfigureAwait(false);

        return new UpdateTimesheetResult(Exists: true);
    }
}
