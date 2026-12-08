using System.ComponentModel;
using System.Globalization;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Timesheets;
using ModelContextProtocol.Server;
using Wolverine;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaGetTimesheetDescription)]
    public static Task<string> HalopsaGetTimesheet(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Timesheet ID")] int id,
        [Description("Agent ID (0 = omit, uses current user context)")] int agentId = 0,
        [Description("Date to retrieve (UTC ISO 8601, e.g. 2026-03-02T00:00:00Z)")] string? date = null,
        CancellationToken cancellationToken = default) =>
        InvokeJson<GetTimesheetQuery, GetTimesheetResult>(bus, appConfig,
            new GetTimesheetQuery(id, agentId != 0 ? agentId : null, string.IsNullOrEmpty(date) ? null : date),
            r => r.Data, cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaUpdateTimesheetDescription)]
    public static Task<string> HalopsaUpdateTimesheet(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Timesheet ID (get from halopsa_get_timesheet or halopsa_query)")] int id,
        [Description("Minutes behind UTC (UTC-8 = 480, UTC+1 = -60). Omit to use the server's configured time zone, or UTC")] int? utcOffset = null,
        [Description("Shift start time in UTC ISO 8601 (e.g. 2026-03-02T15:30:00Z)")] string? startTime = null,
        [Description("Shift end time in UTC ISO 8601 (e.g. 2026-03-02T23:30:00Z)")] string? endTime = null,
        [Description("Submit timesheet for manager approval")] bool submitApproval = false,
        [Description("Approve the timesheet (manager action)")] bool approve = false,
        [Description("Reject the timesheet (manager action)")] bool reject = false,
        [Description("Revert a previously submitted approval")] bool revertApproval = false,
        CancellationToken cancellationToken = default) =>
        Invoke<UpdateTimesheetResult>(bus, appConfig,
            new UpdateTimesheetCommand(id, utcOffset ?? OrgTimeZone.UtcOffsetMinutes(DateTimeOffset.UtcNow), startTime, endTime, submitApproval, approve, reject, revertApproval),
            r => !r.Exists
                ? ToJson(new {
                    success = false,
                    error = $"Timesheet record with ID {id} does not exist. Use halopsa_create_timesheet to create it first, then update with the returned ID."
                })
                : ToJson(new {
                    success = true,
                    timesheet_id = id,
                    message = submitApproval ? $"Timesheet #{id} submitted for approval"
                            : approve ? $"Timesheet #{id} approved"
                            : reject ? $"Timesheet #{id} rejected"
                            : revertApproval ? $"Timesheet #{id} approval reverted"
                            : $"Timesheet #{id} updated"
                }), cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaListTimesheetEventsDescription)]
    public static Task<string> HalopsaListTimesheetEvents(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Start datetime in UTC ISO 8601 (e.g. 2026-03-05T00:00:00Z)")] string? startDate = null,
        [Description("End datetime in UTC ISO 8601 (e.g. 2026-03-06T00:00:00Z)")] string? endDate = null,
        [Description("Filter by agent ID (0 = current user's entries)")] int agentId = 0,
        CancellationToken cancellationToken = default) =>
        Invoke<ListTimesheetEventsResult>(bus, appConfig,
            new ListTimesheetEventsQuery(startDate, endDate, agentId != 0 ? agentId : null),
            r => TrimmedJson(r.Data, ["timesheetevents", "events", "items", "results", "data", "value"],
                HaloPsaMcpConstants.TimesheetEventSummaryFields), cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaUpsertTimesheetEventDescription)]
    public static Task<string> HalopsaUpsertTimesheetEvent(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Event ID to update (0 = create new)")] int id = 0,
        [Description("Ticket ID to link this time entry to")] int? ticketId = null,
        [Description("Agent ID (defaults to current user if omitted)")] int? agentId = null,
        [Description("Start datetime in UTC ISO 8601 (e.g. 2026-03-05T01:00:00Z)")] string? startDate = null,
        [Description("End datetime in UTC ISO 8601 (e.g. 2026-03-05T01:30:00Z)")] string? endDate = null,
        [Description("Time taken in hours (e.g. 0.5 = 30 min)")] double? timeTaken = null,
        [Description("Note / description for this time entry")] string? note = null,
        [Description("Subject / title for this time entry")] string? subject = null,
        [Description("Client ID (0 = no client)")] int? clientId = null,
        [Description("Site ID (0 = no site)")] int? siteId = null,
        CancellationToken cancellationToken = default) =>
        Invoke<UpsertTimesheetEventResult>(bus, appConfig,
            new UpsertTimesheetEventCommand(new TimesheetEventRequest(
                Id: id,
                TicketId: ticketId,
                AgentId: agentId is not (null or 0) ? agentId : null,
                StartDate: startDate,
                EndDate: endDate,
                TimeTaken: timeTaken,
                Note: note,
                Subject: subject,
                ClientId: clientId is not (null or 0) ? clientId : null,
                SiteId: siteId is not (null or 0) ? siteId : null)),
            r => ToJson(new {
                success = true,
                event_id = r.EventId,
                ticket_id = ticketId,
                message = id == 0
                    ? $"Timesheet event created{(r.EventId.HasValue ? $" (ID: {r.EventId})" : "")}"
                    : $"Timesheet event #{id} updated"
            }), cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaCreateTimesheetDescription)]
    public static Task<string> HalopsaCreateTimesheet(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Agent ID (required)")] int agentId,
        [Description("Date of the timesheet day in UTC ISO 8601 (e.g. 2026-03-04T00:00:00Z)")] string date,
        [Description("Shift start time in UTC ISO 8601 (e.g. 2026-03-04T15:30:00Z)")] string? startTime = null,
        [Description("Shift end time in UTC ISO 8601 (e.g. 2026-03-04T23:30:00Z)")] string? endTime = null,
        [Description("Minutes behind UTC (UTC-8 = 480, UTC+1 = -60). Omit to use the server's configured time zone, or UTC")] int? utcOffset = null,
        CancellationToken cancellationToken = default) =>
        InvokeJson<CreateTimesheetCommand, CreateTimesheetResult>(bus, appConfig,
            new CreateTimesheetCommand(agentId, date, startTime, endTime, utcOffset ?? OrgTimeZone.UtcOffsetMinutes(
                DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var day) ? day : DateTimeOffset.UtcNow)),
            r => r.Data, cancellationToken);

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaDeleteTimesheetEventDescription)]
    public static Task<string> HalopsaDeleteTimesheetEvent(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Timesheet event ID to delete")] int id,
        CancellationToken cancellationToken = default) =>
        Invoke<DeleteTimesheetEventResult>(bus, appConfig, new DeleteTimesheetEventCommand(id),
            r => ToJson(new {
                success = true,
                event_id = r.Id,
                message = $"Timesheet event #{r.Id} deleted"
            }), cancellationToken);
}
