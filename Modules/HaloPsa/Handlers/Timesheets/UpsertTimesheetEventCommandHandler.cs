using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Handlers.Timesheets;

public static class UpsertTimesheetEventCommandHandler {
    public static async Task<UpsertTimesheetEventResult> Handle(
        UpsertTimesheetEventCommand query,
        HaloPsaClientFactory factory,
        IHttpContextAccessor contextAccessor,
        CancellationToken cancellationToken) {
        var client = await factory.CreateClientOrThrowAsync(contextAccessor.HttpContext, cancellationToken).ConfigureAwait(false);
        var payload = new[] { query.Request };
        var result = await client.PostAsync<JsonElement>("/api/TimesheetEvent", payload, cancellationToken: cancellationToken).ConfigureAwait(false);

        await client.InvalidateCacheAsync(
            query.Request.TicketId is int ticketId
                ? [HaloPsaCacheTags.Timesheets, HaloPsaCacheTags.Ticket(ticketId)]
                : [HaloPsaCacheTags.Timesheets],
            cancellationToken).ConfigureAwait(false);

        int? eventId = null;
        var created = result.ValueKind == JsonValueKind.Array && result.GetArrayLength() > 0 ? result[0] : result;
        if (created.ValueKind == JsonValueKind.Object && created.TryGetProperty("id", out var idProp)) {
            eventId = idProp.GetInt32();
        }
        return new UpsertTimesheetEventResult(eventId);
    }
}
