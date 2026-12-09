namespace HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;

/// <summary>
/// Query to list tickets from HaloPSA
/// </summary>
public record ListTicketsQuery(
    int Count = 25,
    int? Status = null,
    int? ClientId = null,
    int? AgentId = null,
    string? Search = null,
    int? SiteId = null,
    int? UserId = null,
    int? TicketTypeId = null,
    bool OpenOnly = false
);
