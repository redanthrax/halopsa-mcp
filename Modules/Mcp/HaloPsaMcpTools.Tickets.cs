using System.ComponentModel;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Outcomes;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using ModelContextProtocol.Server;
using Wolverine;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaListTicketsDescription)]
    public static Task<string> HalopsaListTickets(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Maximum number of tickets to return (1-50)")] int count = 10,
        [Description("Filter by status ID (0 = no filter)")] int status = 0,
        [Description("Filter by client ID (0 = no filter)")] int clientId = 0,
        [Description("Filter by agent ID (0 = no filter)")] int agentId = 0,
        [Description("Search query")] string? search = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListTicketsResult>(bus, appConfig,
            new ListTicketsQuery(
                Math.Min(count, 50),
                status != 0 ? status : null,
                clientId != 0 ? clientId : null,
                agentId != 0 ? agentId : null,
                string.IsNullOrEmpty(search) ? null : search),
            r => WithSizeWarning(
                TrimmedJson(r.Data, ["tickets", "items", "results", "data", "value"], HaloPsaMcpConstants.TicketSummaryFields),
                HaloPsaMcpConstants.ListLargeResponseWarningFormat), cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaGetTicketDescription)]
    public static Task<string> HalopsaGetTicket(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Ticket ID")] int id,
        CancellationToken cancellationToken = default) =>
        Invoke<GetTicketResult>(bus, appConfig, new GetTicketQuery(id),
            r => TrimmedJson(r.Data, ["ticket", "tickets", "item", "result", "data", "value"], HaloPsaMcpConstants.TicketDetailFields), cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaCreateTicketDescription)]
    public static Task<string> HalopsaCreateTicket(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Ticket summary/title")] string summary,
        [Description("Ticket details/description")] string? details = null,
        [Description("Client ID (0 = no client)")] int clientId = 0,
        [Description("Agent ID to assign (0 = unassigned)")] int agentId = 0,
        [Description("Status ID (0 = default status)")] int statusId = 0,
        [Description("Priority ID (0 = default priority)")] int priorityId = 0,
        [Description("Ticket type ID (0 = default type)")] int ticketTypeId = 0,
        [Description("Site ID (0 = no site)")] int siteId = 0,
        [Description("First-level category name, e.g. as shown on existing tickets (empty = none). Some tenants require it.")] string? category = null,
        [Description("Impact (0 = none; HaloPSA defaults: 1 = whole company, 2 = multiple users, 3 = single user). Some tenants require it.")] int impact = 0,
        CancellationToken cancellationToken = default) =>
        Invoke<CreateTicketResult>(bus, appConfig,
            new CreateTicketCommand(new CreateTicketRequest {
                Summary = summary,
                Details = details,
                ClientId = clientId != 0 ? clientId : null,
                AgentId = agentId != 0 ? agentId : null,
                StatusId = statusId != 0 ? statusId : null,
                PriorityId = priorityId != 0 ? priorityId : null,
                TicketTypeId = ticketTypeId != 0 ? ticketTypeId : null,
                SiteId = siteId != 0 ? siteId : null,
                Category = string.IsNullOrWhiteSpace(category) ? null : category,
                Impact = impact != 0 ? impact : null
            }),
            r => FormatCreateTicketResponse(r.Data), cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaUpdateTicketDescription)]
    public static Task<string> HalopsaUpdateTicket(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Ticket ID to update")] int id,
        [Description("Updated ticket summary/title")] string summary,
        [Description("Updated ticket details/description")] string? details = null,
        [Description("Client ID (0 = no change)")] int clientId = 0,
        [Description("Agent ID to assign (0 = no change)")] int agentId = 0,
        [Description("Status ID (0 = no change)")] int statusId = 0,
        [Description("Priority ID (0 = no change)")] int priorityId = 0,
        [Description("Ticket type ID (0 = no change)")] int ticketTypeId = 0,
        [Description("Site ID (0 = no change)")] int siteId = 0,
        [Description("End user ID (0 = no change)")] int userId = 0,
        CancellationToken cancellationToken = default) =>
        Invoke<UpdateTicketResult>(bus, appConfig,
            new UpdateTicketCommand(new UpdateTicketRequest(
                Id: id,
                Summary: summary,
                Details: details,
                ClientId: clientId != 0 ? clientId : null,
                AgentId: agentId != 0 ? agentId : null,
                StatusId: statusId != 0 ? statusId : null,
                PriorityId: priorityId != 0 ? priorityId : null,
                TicketTypeId: ticketTypeId != 0 ? ticketTypeId : null,
                SiteId: siteId != 0 ? siteId : null,
                UserId: userId != 0 ? userId : null)),
            r => FormatUpdateTicketResponse(r.Data, id), cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaAddActionDescription)]
    public static Task<string> HalopsaAddAction(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Ticket ID to add action to")] int ticketId,
        [Description("Outcome ID (REQUIRED - use halopsa_get_schema for IDs)")] int outcomeId,
        [Description("Action note (plain text or HTML)")] string? note = null,
        [Description("Time taken in hours (e.g., 0.5 for 30 minutes)")] double? timeTaken = null,
        [Description("New status ID to change ticket to (use halopsa_get_schema for IDs)")] int? newStatus = null,
        [Description("Hide from end user (default: true)")] bool hiddenFromUser = true,
        CancellationToken cancellationToken = default) =>
        Invoke<AddActionResult>(bus, appConfig,
            new AddActionCommand(new AddActionRequest(
                TicketId: ticketId,
                OutcomeId: outcomeId,
                Note: note,
                TimeTaken: timeTaken,
                HiddenFromUser: hiddenFromUser,
                NewStatus: newStatus)),
            r => FormatAddActionResponse(r.Data, ticketId), cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaGetOutcomesDescription)]
    public static Task<string> HalopsaGetOutcomes(
        AppConfig appConfig,
        IMessageBus bus,
        CancellationToken cancellationToken = default) =>
        Invoke<GetOutcomesResult>(bus, appConfig, new GetOutcomesQuery(),
            r => TrimmedJson(r.Data, ["outcomes", "items", "results", "data", "value"], HaloPsaMcpConstants.OutcomeSummaryFields), cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaListActionsDescription)]
    public static Task<string> HalopsaListActions(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Ticket ID")] int ticketId,
        [Description("Maximum number of actions to return (1-50)")] int count = 10,
        CancellationToken cancellationToken = default) =>
        Invoke<ListActionsResult>(bus, appConfig, new ListActionsQuery(ticketId, Math.Min(count, 50)),
            r => WithSizeWarning(
                TrimmedJson(r.Data, ["actions", "items", "results", "data", "value"], HaloPsaMcpConstants.ActionSummaryFields),
                HaloPsaMcpConstants.ActionsLargeResponseWarningFormat), cancellationToken);

    internal static string FormatCreateTicketResponse(JsonElement result) {
        int? ticketId = null;
        string? summary = null;
        int? statusId = null;

        if (FirstObject(result) is { } ticket) {
            if (ticket.TryGetProperty("id", out var id)) {
                ticketId = id.GetInt32();
            }

            if (ticket.TryGetProperty("summary", out var s)) {
                summary = s.GetString();
            }

            if (ticket.TryGetProperty("status_id", out var st)) {
                statusId = st.GetInt32();
            }
        }

        return ToJson(new {
            success = true,
            ticket_id = ticketId,
            summary,
            status_id = statusId,
            message = ticketId.HasValue ? $"Ticket #{ticketId} created successfully" : "Ticket created"
        });
    }

    private static string FormatUpdateTicketResponse(JsonElement result, int ticketId) {
        var first = FirstObject(result);
        var summary = first?.TryGetProperty("summary", out var sv) == true ? sv.GetString() : null;
        int? statusId = first?.TryGetProperty("status_id", out var stv) == true ? stv.GetInt32() : null;
        return ToJson(new {
            success = true,
            ticket_id = ticketId,
            summary,
            status_id = statusId,
            message = $"Ticket #{ticketId} updated successfully"
        });
    }

    private static string FormatAddActionResponse(JsonElement result, int ticketId) {
        int? actionId = null;
        string? outcome = null;
        double? timeTaken = null;

        var first = FirstObject(result);
        if (first.HasValue) {
            if (first.Value.TryGetProperty("id", out var id)) {
                actionId = id.GetInt32();
            }

            if (first.Value.TryGetProperty("outcome", out var o)) {
                outcome = o.GetString();
            }

            if (first.Value.TryGetProperty("timetaken", out var t)) {
                timeTaken = t.GetDouble();
            }
        }

        return ToJson(new {
            success = true,
            ticket_id = ticketId,
            action_id = actionId,
            outcome,
            time_taken_hours = timeTaken,
            message = $"Action added to ticket #{ticketId}"
        });
    }
}
