using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Reports;

public record ListReportsResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
