using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Users;

public record ListUsersResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
