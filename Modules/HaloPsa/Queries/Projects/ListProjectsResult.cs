using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Projects;

public record ListProjectsResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
