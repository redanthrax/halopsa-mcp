using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.KnowledgeBase;

public record ListKbArticlesResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck);
