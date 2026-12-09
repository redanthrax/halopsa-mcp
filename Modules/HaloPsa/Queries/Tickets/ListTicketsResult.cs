using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;

public record ListTicketsResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
