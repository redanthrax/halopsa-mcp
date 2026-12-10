using System.Globalization;
using System.Net;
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
        var agentId = query.AgentId ?? await SignedInAgentIdAsync(client, cancellationToken).ConfigureAwait(false);
        queryParams["agent_id"] = agentId.ToString(CultureInfo.InvariantCulture);

        var result = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.List, "/api/TimesheetEvent", queryParams, [HaloPsaCacheTags.TimesheetEvents], cancellationToken).ConfigureAwait(false);
        return new ListTimesheetEventsResult(result);
    }

    private static async Task<int> SignedInAgentIdAsync(HaloPsaClient client, CancellationToken cancellationToken) {
        JsonElement me;
        try {
            me = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, "/api/Agent/me", null,
                [HaloPsaCacheTags.Collection("Agent")], cancellationToken).ConfigureAwait(false);
        } catch (HaloPsaApiException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) {
            throw new ToolInputException("pass agent_id: the signed-in account isn't an agent, so there are no entries of its own to list");
        }
        return me.ValueKind == JsonValueKind.Object && me.TryGetProperty("id", out var id) && id.TryGetInt32(out var value) && value > 0
            ? value
            : throw new ToolInputException("pass agent_id: HaloPSA didn't say which agent is signed in");
    }
}
