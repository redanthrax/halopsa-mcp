using System.Text.Json;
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

        int? eventId = null;
        if (result.ValueKind == JsonValueKind.Array && result.GetArrayLength() > 0) {
            var first = result[0];
            if (first.TryGetProperty("id", out var idProp)) {
                eventId = idProp.GetInt32();
            }
        } else if (result.ValueKind == JsonValueKind.Object) {
            if (result.TryGetProperty("id", out var idProp)) {
                eventId = idProp.GetInt32();
            }
        }
        return new UpsertTimesheetEventResult(eventId);
    }
}
