using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Appointments;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Appointments;

public static class ListAppointmentsHandler {
    public static async Task<ListAppointmentsResult> Handle(
        ListAppointmentsQuery query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var queryParams = new Dictionary<string, string>();

        if (!query.AllAgents && query.AgentId is null) {
            query = query with { AgentId = await SignedInAgent.IdAsync(client, cancellationToken).ConfigureAwait(false) };
        }
        if (query.AgentId.HasValue) {
            queryParams["agents"] = query.AgentId.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrEmpty(query.StartDate)) {
            queryParams["start_date"] = query.StartDate;
        }

        if (!string.IsNullOrEmpty(query.EndDate)) {
            queryParams["end_date"] = query.EndDate;
        }

        var page = (await HaloPsaPaging.FetchAsync(
                client, HaloPsaCacheTier.List, "/api/Appointment", queryParams, query.Count, [HaloPsaCacheTags.Collection("Appointment")], cancellationToken)
            .ConfigureAwait(false))
            .Recheck(row => query.AgentId is not { } agentId || ForAgent(row, agentId));
        return new ListAppointmentsResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck);
    }

    internal static bool ForAgent(JsonElement row, int agentId) =>
        HaloPsaJson.Int(row, "agent_id") is not { } owner || owner == agentId
        || (row.TryGetProperty("agents", out var agents) && agents.ValueKind == JsonValueKind.Array
            && agents.EnumerateArray().Any(a => AgentId(a) == agentId));

    private static int? AgentId(JsonElement agent) =>
        agent.ValueKind == JsonValueKind.Number && agent.TryGetInt32(out var id) ? id : HaloPsaJson.Int(agent, "id") ?? HaloPsaJson.Int(agent, "agent_id");
}
