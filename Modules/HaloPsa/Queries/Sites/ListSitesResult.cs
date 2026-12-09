using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Sites;

public record ListSitesResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
