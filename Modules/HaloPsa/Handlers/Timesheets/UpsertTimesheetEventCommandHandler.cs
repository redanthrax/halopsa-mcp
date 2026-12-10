using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Timesheets;

public static class UpsertTimesheetEventCommandHandler {
    internal const int BreakEventType = 1;

    public static async Task<UpsertTimesheetEventResult> Handle(
        UpsertTimesheetEventCommand query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var request = query.Request;
        if (request is { BreakType: > 0, EventType: null }) {
            request = request with { EventType = BreakEventType };
        } else if (request.BreakType > 0 && request.EventType != BreakEventType) {
            throw new ToolInputException($"a break is event_type {BreakEventType}: leave event_type out when setting break_type");
        }
        if (request is { Id: 0, EventType: null }) {
            // HaloPSA rejects a new event without event_type (TSEeventid is NOT NULL), and type 0 without a ticket makes it log a new closed ticket.
            request = request.TicketId is > 0
                ? request with { EventType = 0 }
                : throw new ToolInputException(
                    "pass ticket_id, or set event_type for time that isn't on a ticket: HaloPSA records type 0 without a ticket as a new closed ticket");
        }
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        if (request is { Id: 0, AgentId: null }) {
            request = request with { AgentId = await SignedInAgent.IdAsync(client, cancellationToken).ConfigureAwait(false) };
        }
        var payload = new[] { request };
        var result = await client.PostAsync<JsonElement>("/api/TimesheetEvent", payload, cancellationToken: cancellationToken).ConfigureAwait(false);

        List<string> tags = [HaloPsaCacheTags.TimesheetEvents, HaloPsaCacheTags.Resource(HaloPsaCacheTags.TimesheetArea)];
        if (query.Request.Id > 0) {
            tags.Add(HaloPsaCacheTags.Entity(HaloPsaCacheTags.TimesheetEventArea, query.Request.Id));
        }
        if (query.Request.TicketId is int ticketId) {
            tags.AddRange([HaloPsaCacheTags.Ticket(ticketId), HaloPsaCacheTags.Tickets]);
        }
        await client.InvalidateCacheAsync(tags, cancellationToken).ConfigureAwait(false);

        int? eventId = null;
        var created = result.ValueKind == JsonValueKind.Array && result.GetArrayLength() > 0 ? result[0] : result;
        if (created.ValueKind == JsonValueKind.Object && created.TryGetProperty("id", out var idProp)) {
            eventId = idProp.GetInt32();
        }
        return new UpsertTimesheetEventResult(eventId);
    }
}
