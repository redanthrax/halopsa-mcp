using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Patterns;
using HaloPsaMcp.Modules.Workflow;
using ModelContextProtocol.Server;
using Wolverine;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaListTicketsDescription)]
    public static Task<string> HalopsaListTickets(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most tickets to return (1-500, default 25); pages of 100 are fetched until a short page")] int limit = 25,
        [Description("Status ID (halopsa_list_lookups kind=status)")] int? status_id = null,
        [Description("Client ID")] int? client_id = null,
        [Description("Site ID")] int? site_id = null,
        [Description("Assigned agent ID")] int? agent_id = null,
        [Description("End user ID")] int? user_id = null,
        [Description("Ticket type ID")] int? ticket_type_id = null,
        [Description("Only open tickets")] bool open_only = false,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListTicketsResult>(bus, appConfig,
            new ListTicketsQuery(limit, status_id, client_id, agent_id, string.IsNullOrWhiteSpace(search) ? null : search,
                site_id, user_id, ticket_type_id, open_only),
            r => RenderRows("tickets", r, HaloPsaMcpConstants.TicketSummaryFields, excerpt: ListExcerpt.TicketDetails), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaGetTicketDescription)]
    public static Task<string> HalopsaGetTicket(
        AppConfig appConfig,
        IMessageBus bus,
        PatternHub playbooks,
        [Description("Ticket ID")] int id,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<GetTicketResult>(bus, appConfig, new GetTicketQuery(id), async result => {
            var trimmed = TrimFields(
                UnwrapCollectionPayload(result.Data, "ticket", "tickets", "item", "result", "data", "value"),
                HaloPsaMcpConstants.TicketDetailFields);
            if (trimmed.ValueKind == JsonValueKind.Object &&
                await BuildTicketPlaybookHintAsync(playbooks, trimmed, cancellationToken).ConfigureAwait(false) is { } hint) {
                var node = JsonNode.Parse(trimmed.GetRawText()) as JsonObject;
                if (node is not null) {
                    node["_playbooks"] = hint;
                    return ToJson(node);
                }
            }
            return ToJson(trimmed);
        }, cancellationToken);

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaCreateTicketDescription)]
    public static Task<string> HalopsaCreateTicket(
        AppConfig appConfig,
        IMessageBus bus,
        AttachmentOptions attachmentOptions,
        [Description("Summary (title)")] string summary,
        [Description("Details (plain text or HTML)")] string? details = null,
        [Description("Client ID")] int? client_id = null,
        [Description("Site ID")] int? site_id = null,
        [Description("End user ID")] int? user_id = null,
        [Description("Agent ID to assign")] int? agent_id = null,
        [Description("Team name to assign")] string? team = null,
        [Description("Ticket type ID (halopsa_get_ticket_type shows its form fields)")] int? ticket_type_id = null,
        [Description("Priority ID")] int? priority_id = null,
        [Description("Initial status ID; omit for the ticket type's default")] int? status_id = null,
        [Description("Category 1 value as text (halopsa_list_lookups kind=category list=1)")] string? category_1 = null,
        [Description("Category 2 value as text")] string? category_2 = null,
        [Description("Category 3 value as text")] string? category_3 = null,
        [Description("Category 4 value as text")] string? category_4 = null,
        [Description("Impact ID (halopsa_list_lookups kind=impact)")] int? impact = null,
        [Description("Urgency ID (halopsa_list_lookups kind=urgency)")] int? urgency = null,
        [Description("Custom field values as a JSON array, e.g. [{\"id\":12,\"value\":\"x\"}]")] JsonElement? custom_fields = null,
        [Description("Files as a JSON array of {filename, data, content_type?}; data is base64 or a data URI")] JsonElement? attachments = null,
        [Description("Let HaloPSA email the end user an acknowledgement (default false: no email)")] bool send_email = false,
        CancellationToken cancellationToken = default) {
        var files = Uploads(attachments, attachmentOptions);
        var request = new CreateTicketRequest {
            Summary = string.IsNullOrWhiteSpace(summary) ? throw new ToolInputException("summary is required") : summary,
            Details = details,
            ClientId = client_id,
            SiteId = site_id,
            UserId = user_id,
            AgentId = agent_id,
            Team = Blank(team),
            TicketTypeId = ticket_type_id,
            PriorityId = priority_id,
            StatusId = status_id,
            Category = Blank(category_1),
            Category2 = Blank(category_2),
            Category3 = Blank(category_3),
            Category4 = Blank(category_4),
            Impact = impact,
            Urgency = urgency,
            CustomFields = CustomFields(custom_fields),
            SendAck = send_email,
            Attachments = files.Count > 0 ? files : null
        };
        return Invoke<CreateTicketResult>(bus, appConfig, new CreateTicketCommand(request),
            r => FormatCreateTicketResponse(r.Data, r.NotApplied), cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaUpdateTicketDescription)]
    public static Task<string> HalopsaUpdateTicket(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Ticket ID")] int id,
        [Description("New summary")] string? summary = null,
        [Description("New details")] string? details = null,
        [Description("Client ID")] int? client_id = null,
        [Description("Site ID")] int? site_id = null,
        [Description("End user ID (also sets the user's client and site)")] int? user_id = null,
        [Description("Agent ID")] int? agent_id = null,
        [Description("Team name")] string? team = null,
        [Description("Ticket type ID")] int? ticket_type_id = null,
        [Description("Priority ID")] int? priority_id = null,
        [Description("Category 1 value as text")] string? category_1 = null,
        [Description("Category 2 value as text")] string? category_2 = null,
        [Description("Category 3 value as text")] string? category_3 = null,
        [Description("Category 4 value as text")] string? category_4 = null,
        [Description("Impact ID")] int? impact = null,
        [Description("Urgency ID")] int? urgency = null,
        CancellationToken cancellationToken = default) =>
        Invoke<UpdateTicketResult>(bus, appConfig,
            new UpdateTicketCommand(new UpdateTicketRequest(
                Id: id,
                Summary: Blank(summary),
                Details: details,
                ClientId: client_id,
                AgentId: agent_id,
                PriorityId: priority_id,
                TicketTypeId: ticket_type_id,
                SiteId: site_id,
                UserId: user_id,
                Team: Blank(team),
                Category1: Blank(category_1),
                Category2: Blank(category_2),
                Category3: Blank(category_3),
                Category4: Blank(category_4),
                Impact: impact,
                Urgency: urgency)),
            r => FormatUpdateTicketResponse(r, id), cancellationToken);

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaAddActionDescription)]
    public static async Task<string> HalopsaAddAction(
        AppConfig appConfig,
        IMessageBus bus,
        AttachmentOptions attachmentOptions,
        ApiCatalogService catalogs,
        ApiCatalogOverlay overlay,
        PatternHub playbooks,
        [Description("Ticket ID")] int ticket_id,
        [Description("Outcome ID (halopsa_list_lookups kind=outcome; halopsa_get_outcome shows its fields)")] int outcome_id,
        [Description("Note as HTML, or plain text whose line breaks are kept")] string? note = null,
        [Description("Time taken in hours, e.g. 0.5")] double? time_taken = null,
        [Description("Status to move the ticket to; omit to keep the current status (an outcome's default status is not applied)")] int? new_status_id = null,
        [Description("Hide the action from the end user (default true)")] bool hidden_from_user = true,
        [Description("Let HaloPSA send the outcome's email (default false: no email)")] bool send_email = false,
        [Description("Email the action to these addresses (semicolon-separated); implies send_email")] string? email_to = null,
        [Description("Files as a JSON array of {filename, data, content_type?}; data is base64 or a data URI")] JsonElement? attachments = null,
        [Description("Action category 1 as text (new_category1; values from halopsa_list_lookups kind=category list=1)")] string? category_1 = null,
        [Description("Action category 2 as text (new_category2, e.g. a resolution category; kind=category list=2)")] string? category_2 = null,
        [Description("Action category 3 as text (new_category3)")] string? category_3 = null,
        [Description("Action category 4 as text (new_category4)")] string? category_4 = null,
        [Description("Other action fields as a JSON object, e.g. {\"chargerate\":3}; names are checked against HaloPSA's Actions schema")] JsonElement? fields = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default) {
        await ApprovalCommandGuard.EnsureAllowedAsync(
            WorkflowApprovals.HasCommand(note) || ApprovalCommandGuard.HasCommand(fields), server, cancellationToken).ConfigureAwait(false);
        var files = Uploads(attachments, attachmentOptions);
        var actionFields = ActionFieldInput.Parse(fields, [category_1, category_2, category_3, category_4], catalogs.Catalog, overlay.SideEffectBodyFlags);
        return await InvokeAsync<AddActionResult>(bus, appConfig,
            new AddActionCommand(
                TicketId: ticket_id,
                OutcomeId: outcome_id,
                Note: note,
                TimeTaken: time_taken,
                NewStatusId: new_status_id,
                HiddenFromUser: hidden_from_user,
                SendEmail: send_email,
                EmailTo: email_to,
                Attachments: files,
                Fields: actionFields),
            async r => {
                var hint = r.StatusApplied
                    ? await BuildTextPlaybookHintAsync(playbooks, note, cancellationToken).ConfigureAwait(false)
                    : null;
                return FormatAddActionResponse(r, ticket_id, hint);
            }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description(HaloPsaMcpConstants.HalopsaListActionsDescription)]
    public static Task<string> HalopsaListActions(
        AppConfig appConfig,
        IMessageBus bus,
        PatternHub playbooks,
        [Description("Ticket ID")] int ticket_id,
        [Description("Most actions to return (1-500, default 20)")] int limit = 20,
        CancellationToken cancellationToken = default) =>
        InvokeAsync<ListActionsResult>(bus, appConfig, new ListActionsQuery(ticket_id, limit),
            async r => {
                var hint = await BuildActionsPlaybookHintAsync(playbooks, r.Rows, cancellationToken).ConfigureAwait(false);
                var extra = hint is not null ? new JsonObject { ["_playbooks"] = hint } : null;
                return RenderRows("actions", r, HaloPsaMcpConstants.ActionSummaryFields, extra: extra);
            }, cancellationToken);

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<AttachmentUpload> Uploads(JsonElement? attachments, AttachmentOptions options) =>
        [.. AttachmentData.ParseList(attachments).Select(a => AttachmentData.ToUpload(a, options.MaxBytes))];

    private static JsonElement? CustomFields(JsonElement? value) {
        if (value is not { } fields || fields.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) {
            return null;
        }
        if (fields.ValueKind == JsonValueKind.String) {
            try {
                return CustomFields(JsonElement.Parse(fields.GetString() ?? "null"));
            } catch (JsonException) {
                throw new ToolInputException("custom_fields must be a JSON array of {id, value} objects");
            }
        }
        return fields.ValueKind == JsonValueKind.Array && fields.EnumerateArray().All(f => f.ValueKind == JsonValueKind.Object)
            ? fields
            : throw new ToolInputException("custom_fields must be a JSON array of {id, value} objects");
    }

    internal static string FormatCreateTicketResponse(JsonElement result, IReadOnlyList<FieldMismatch>? notApplied = null) {
        var ticket = HaloPsaJson.First(result);
        var ticketId = ticket is { } t ? HaloPsaJson.Int(t, "id") : null;
        var mismatches = notApplied ?? [];
        return ToJson(new {
            success = ticketId.HasValue && mismatches.Count == 0,
            ticket_id = ticketId,
            summary = ticket is { } s ? HaloPsaJson.String(s, "summary") : null,
            status_id = ticket is { } st ? HaloPsaJson.Int(st, "status_id") : null,
            not_applied = mismatches.Count > 0 ? mismatches.Select(Mismatch) : null,
            message = !ticketId.HasValue
                ? "HaloPSA didn't return the new ticket's ID. Check with halopsa_list_tickets before trying again: it may have been created."
                : mismatches.Count > 0
                    ? $"Ticket #{ticketId} was created, but HaloPSA saved some fields differently (see not_applied)."
                    : $"Ticket #{ticketId} created successfully"
        });
    }

    private static string FormatUpdateTicketResponse(UpdateTicketResult result, int ticketId) {
        var ticket = HaloPsaJson.First(result.Data);
        return ToJson(new {
            success = result.NotApplied.Count == 0,
            ticket_id = ticketId,
            summary = ticket is { } s ? HaloPsaJson.String(s, "summary") : null,
            status_id = ticket is { } st ? HaloPsaJson.Int(st, "status_id") : null,
            not_applied = result.NotApplied.Count > 0 ? result.NotApplied.Select(Mismatch) : null,
            message = result.NotApplied.Count == 0
                ? $"Ticket #{ticketId} updated; the saved ticket was read back and matches."
                : $"Ticket #{ticketId} was saved, but reading it back shows HaloPSA kept other values for some fields (see not_applied)."
        });
    }

    private static object Mismatch(FieldMismatch m) => new { field = m.Field, requested = m.Requested, saved = m.Actual };

    internal static string FormatAddActionResponse(AddActionResult result, int ticketId, JsonObject? playbooksHint = null) {
        var action = HaloPsaJson.First(result.Data);
        var actionId = action is { } a ? HaloPsaJson.Int(a, "id") : null;
        var statusChange = result.StatusBefore != result.StatusRequested;
        string message;
        if (!result.StatusApplied) {
            message = $"Action{(actionId is { } id ? $" #{id}" : "")} was added to ticket #{ticketId}, but the ticket's status is " +
                      $"{result.StatusAfter?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}, not {result.StatusRequested}: " +
                      "HaloPSA drops a status the ticket's workflow step doesn't allow. Move the workflow on in HaloPSA, or use a status it allows.";
        } else if (statusChange) {
            message = $"Action added to ticket #{ticketId}; status changed from {result.StatusBefore} to {result.StatusRequested} (read back).";
        } else {
            message = $"Action added to ticket #{ticketId}; status kept at {result.StatusRequested}" +
                      (TicketStatuses.IsClosed(result.StatusRequested) ? " (the ticket stays closed)." : ".");
        }
        var payload = new JsonObject {
            ["success"] = actionId.HasValue && result.StatusApplied,
            ["ticket_id"] = ticketId,
            ["action_id"] = actionId,
            ["outcome"] = action is { } o ? HaloPsaJson.String(o, "outcome") : null,
            ["status"] = new JsonObject {
                ["before"] = result.StatusBefore,
                ["requested"] = result.StatusRequested,
                ["after"] = result.StatusAfter,
                ["applied"] = result.StatusApplied
            },
            ["sendemail"] = result.EmailRequested,
            ["message"] = message
        };
        if (playbooksHint is not null) {
            payload["_playbooks"] = playbooksHint;
        }
        return ToJson(payload);
    }
}
