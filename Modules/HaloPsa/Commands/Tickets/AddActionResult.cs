using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

public record AddActionResult(JsonElement Data, int? StatusBefore, int StatusRequested, int? StatusAfter, bool EmailRequested) {
    public bool StatusApplied => StatusAfter == StatusRequested;
}
