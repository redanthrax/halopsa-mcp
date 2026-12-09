using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

public record UpdateTicketResult(JsonElement Data, IReadOnlyList<FieldMismatch> NotApplied);
