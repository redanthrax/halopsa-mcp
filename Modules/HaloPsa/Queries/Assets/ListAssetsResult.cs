using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries.Assets;

public record ListAssetsResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck, string? Note = null)
    : PagedListResult(Rows, MoreAvailable, DroppedByRecheck, Note);
