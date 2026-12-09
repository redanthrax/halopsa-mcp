using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

public record CreateTicketResult(JsonElement Data, IReadOnlyList<FieldMismatch> NotApplied);
