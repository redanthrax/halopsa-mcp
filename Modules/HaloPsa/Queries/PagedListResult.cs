using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Queries;

/// <summary>A paged list, with how many rows were dropped because HaloPSA ignored a filter.</summary>
public record PagedListResult(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int DroppedByRecheck, string? Note = null);
