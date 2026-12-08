using HaloPsaMcp.Modules.HaloPsa.Models;

namespace HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

/// <summary>
/// Query to create a new ticket in HaloPSA
/// </summary>
public record CreateTicketCommand(CreateTicketRequest Request);