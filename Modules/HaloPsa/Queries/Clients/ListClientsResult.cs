using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Clients;

public record ListClientsResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
