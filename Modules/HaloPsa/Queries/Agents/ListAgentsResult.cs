using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Agents;

public record ListAgentsResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
