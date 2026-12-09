using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Reports;

public record RunReportResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, string? Name)
    : PagedListResult(Rows, MoreAvailable, 0);
