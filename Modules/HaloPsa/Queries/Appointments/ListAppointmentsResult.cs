using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Appointments;

public record ListAppointmentsResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
