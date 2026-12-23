using System.ComponentModel;
using System.Globalization;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Appointments;
using HaloPsaMcp.Modules.HaloPsa.Queries.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using ModelContextProtocol.Server;
using Wolverine;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaGetTimesheetDescription)]
    public static Task<string> HalopsaGetTimesheet(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Timesheet ID; omit to find the day by agent_id and date")] int? id = null,
        [Description("Agent ID, with date; omit for the signed-in agent")] int? agent_id = null,
        [Description("Day to retrieve (UTC ISO 8601, e.g. 2026-03-02T00:00:00Z) when id is omitted")] string? date = null,
        [Description("Minutes behind UTC (UTC-8 = 480, UTC+1 = -60) for the day's boundaries. Omit to use the server's configured time zone, or UTC")] int? utc_offset = null,
        CancellationToken cancellationToken = default) {
        if (id is not > 0 && string.IsNullOrWhiteSpace(date)) {
            throw new ToolInputException("pass id, or date (agent_id defaults to the signed-in agent)");
        }
        return InvokeJson<GetTimesheetQuery, GetTimesheetResult>(bus, appConfig,
            new GetTimesheetQuery(id is > 0 ? id.Value : 0, agent_id is > 0 ? agent_id : null, string.IsNullOrWhiteSpace(date) ? null : date,
                utc_offset ?? OrgTimeZone.UtcOffsetMinutes(
                    DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var day) ? day : DateTimeOffset.UtcNow)),
            r => r.Data, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaUpdateTimesheetDescription)]
    public static Task<string> HalopsaUpdateTimesheet(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Timesheet ID (get from halopsa_get_timesheet or halopsa_query)")] int id,
        [Description("Minutes behind UTC (UTC-8 = 480, UTC+1 = -60). Omit to use the server's configured time zone, or UTC")] int? utc_offset = null,
        [Description("Shift start time in UTC ISO 8601 (e.g. 2026-03-02T15:30:00Z)")] string? start_time = null,
        [Description("Shift end time in UTC ISO 8601 (e.g. 2026-03-02T23:30:00Z)")] string? end_time = null,
        [Description("Submit timesheet for manager approval")] bool submit_approval = false,
        [Description("Approve the timesheet (manager action)")] bool approve = false,
        [Description("Reject the timesheet (manager action)")] bool reject = false,
        [Description("Revert a previously submitted approval")] bool revert_approval = false,
        CancellationToken cancellationToken = default) =>
        Invoke<UpdateTimesheetResult>(bus, appConfig,
            new UpdateTimesheetCommand(id, utc_offset ?? OrgTimeZone.UtcOffsetMinutes(DateTimeOffset.UtcNow), start_time, end_time, submit_approval, approve, reject, revert_approval),
            r => !r.Exists
                ? ToJson(new {
                    success = false,
                    error = $"Timesheet record with ID {id} does not exist. Use halopsa_create_timesheet to create it first, then update with the returned ID."
                })
                : ToJson(new {
                    success = true,
                    timesheet_id = id,
                    message = submit_approval ? $"Timesheet #{id} submitted for approval"
                            : approve ? $"Timesheet #{id} approved"
                            : reject ? $"Timesheet #{id} rejected"
                            : revert_approval ? $"Timesheet #{id} approval reverted"
                            : $"Timesheet #{id} updated"
                }), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaListTimesheetEventsDescription)]
    public static Task<string> HalopsaListTimesheetEvents(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Start datetime in UTC ISO 8601 (e.g. 2026-03-05T00:00:00Z)")] string? start_date = null,
        [Description("End datetime in UTC ISO 8601 (e.g. 2026-03-06T00:00:00Z)")] string? end_date = null,
        [Description("Agent ID; omit for the signed-in agent's own entries")] int? agent_id = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListTimesheetEventsResult>(bus, appConfig,
            new ListTimesheetEventsQuery(start_date, end_date, agent_id is > 0 ? agent_id : null),
            r => TrimmedJson(r.Data, ["timesheetevents", "events", "items", "results", "data", "value"],
                HaloPsaMcpConstants.TimesheetEventSummaryFields), cancellationToken);

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaUpsertTimesheetEventDescription)]
    public static Task<string> HalopsaUpsertTimesheetEvent(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Event ID to update (0 = create new)")] int id = 0,
        [Description("Ticket ID to link this time entry to")] int? ticket_id = null,
        [Description("Agent ID; new entries default to the signed-in agent")] int? agent_id = null,
        [Description("Start datetime in UTC ISO 8601 (e.g. 2026-03-05T01:00:00Z)")] string? start_date = null,
        [Description("End datetime in UTC ISO 8601 (e.g. 2026-03-05T01:30:00Z)")] string? end_date = null,
        [Description("Time taken in hours (e.g. 0.5 = 30 min)")] double? time_taken = null,
        [Description("Note / description for this time entry")] string? note = null,
        [Description("Subject / title for this time entry")] string? subject = null,
        [Description("Client ID")] int? client_id = null,
        [Description("Site ID")] int? site_id = null,
        [Description("HaloPSA event type id. New entries with ticket_id default to 0 (time on that ticket); new entries without a ticket must set it, because HaloPSA records type 0 without a ticket as a new closed ticket. Updates keep the existing type unless set")] int? event_type = null,
        [Description("Record the entry as a break of this type (halopsa_list_lookups kind=lookup lookup_id=86, e.g. 1 Break Time, 2 Lunch Time); sets event_type to 1")] int? break_type = null,
        [Description("Note for a break")] string? break_note = null,
        CancellationToken cancellationToken = default) =>
        Invoke<UpsertTimesheetEventResult>(bus, appConfig,
            new UpsertTimesheetEventCommand(new TimesheetEventRequest(
                Id: id,
                TicketId: ticket_id,
                AgentId: agent_id is not (null or 0) ? agent_id : null,
                StartDate: start_date,
                EndDate: end_date,
                TimeTaken: time_taken,
                Note: note,
                Subject: subject,
                EventType: event_type,
                ClientId: client_id is not (null or 0) ? client_id : null,
                SiteId: site_id is not (null or 0) ? site_id : null,
                BreakType: break_type is > 0 ? break_type : null,
                BreakNote: break_note)),
            r => ToJson(new {
                success = true,
                event_id = r.EventId,
                ticket_id,
                message = (id == 0
                    ? $"Timesheet event created{(r.EventId.HasValue ? $" (ID: {r.EventId})" : "")}"
                    : $"Timesheet event #{id} updated")
                    + (ticket_id is > 0 && id != 0
                        ? $". HaloPSA logged this save as another Log Time action on ticket #{ticket_id}; the earlier one stays, so check the ticket's time."
                        : "")
            }), cancellationToken);

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaCreateTimesheetDescription)]
    public static Task<string> HalopsaCreateTimesheet(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Agent ID (required)")] int agent_id,
        [Description("Date of the timesheet day in UTC ISO 8601 (e.g. 2026-03-04T00:00:00Z)")] string date,
        [Description("Shift start time in UTC ISO 8601 (e.g. 2026-03-04T15:30:00Z)")] string? start_time = null,
        [Description("Shift end time in UTC ISO 8601 (e.g. 2026-03-04T23:30:00Z)")] string? end_time = null,
        [Description("Minutes behind UTC (UTC-8 = 480, UTC+1 = -60). Omit to use the server's configured time zone, or UTC")] int? utc_offset = null,
        CancellationToken cancellationToken = default) =>
        InvokeJson<CreateTimesheetCommand, CreateTimesheetResult>(bus, appConfig,
            new CreateTimesheetCommand(agent_id, date, start_time, end_time, utc_offset ?? OrgTimeZone.UtcOffsetMinutes(
                DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var day) ? day : DateTimeOffset.UtcNow)),
            r => r.Data, cancellationToken);

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaDeleteTimesheetEventDescription + " " + DeleteConfirmationNote)]
    public static Task<string> HalopsaDeleteTimesheetEvent(
        AppConfig appConfig,
        IMessageBus bus,
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        ApiPolicy policy,
        ApiConfirmationTokens confirmationTokens,
        [Description("Timesheet event ID to delete")] int id,
        [Description("true to delete with confirmation_token; omit or false to preview only")] bool confirm = false,
        [Description("Token from a previous preview, when the client can't ask the user")] string? confirmation_token = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        return WithClient(clientFactory, httpContextAccessor, appConfig, client => ConfirmDeleteAsync(
            client, server, policy, confirmationTokens, $"/api/TimesheetEvent/{id}", confirm, confirmation_token,
            () => Invoke<DeleteTimesheetEventResult>(bus, appConfig, new DeleteTimesheetEventCommand(id),
                r => ToJson(new {
                    success = true,
                    event_id = r.Id,
                    message = $"Timesheet event #{r.Id} deleted. If it was on a ticket, HaloPSA keeps its Log Time actions there."
                }), cancellationToken), cancellationToken), cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA appointments in a UTC ISO 8601 date range: the signed-in agent's own unless agent_id or all_agents is set.")]
    public static Task<string> HalopsaListAppointments(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most appointments to return (1-500, default 25)")] int limit = 25,
        [Description("Agent ID; omit for the signed-in agent's own appointments")] int? agent_id = null,
        [Description("Start datetime in UTC ISO 8601 (optional)")] string? start_date = null,
        [Description("End datetime in UTC ISO 8601 (optional)")] string? end_date = null,
        [Description("Every agent's appointments that HaloPSA lets you see, instead of your own")] bool all_agents = false,
        CancellationToken cancellationToken = default) =>
        Invoke<ListAppointmentsResult>(
            bus, appConfig,
            new ListAppointmentsQuery(
                limit,
                agent_id is > 0 ? agent_id : null,
                string.IsNullOrEmpty(start_date) ? null : start_date,
                string.IsNullOrEmpty(end_date) ? null : end_date,
                all_agents && agent_id is not > 0),
            r => RenderRows("appointments", r, null), cancellationToken);
}
