using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Reports;

public record ListSurveysResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
