using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Contracts;

public record ListContractsResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
