using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Queries;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Workflow;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private static readonly string[] SlaSummaryFields = [
        "id", "name", "hours_are_techs_local_time", "workday_id", "workday_name",
        "autoreleaseoption", "trackslafixbytime", "trackslaresponsetime", "inactive"
    ];

    private static readonly string[] RecurringInvoiceSummaryFields = [
        "id", "client_id", "client_name", "site_id", "contract_id", "contract_ref", "reference",
        "nextcreationdate", "lastcreated", "total", "tax_total", "period", "disabled", "inactive", "currency_code"
    ];

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Link a HaloPSA child/duplicate ticket to a parent ticket by setting parent_id, then read the child ticket back to confirm.")]
    public static Task<string> HalopsaLinkTickets(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Child ticket ID to link")] int child_ticket_id,
        [Description("Parent ticket ID")] int parent_ticket_id,
        CancellationToken cancellationToken = default) {
        if (child_ticket_id <= 0 || parent_ticket_id <= 0) {
            throw new ToolInputException("child_ticket_id and parent_ticket_id must be positive integers");
        }
        if (child_ticket_id == parent_ticket_id) {
            throw new ToolInputException("child_ticket_id and parent_ticket_id must be different tickets");
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var payload = new Dictionary<string, object> {
                ["id"] = child_ticket_id,
                ["parent_id"] = parent_ticket_id
            };
            await client.PostAsync<JsonElement>("/api/Tickets", new[] { payload }, cancellationToken: cancellationToken).ConfigureAwait(false);
            await client.InvalidateCacheAsync(
                [HaloPsaCacheTags.Ticket(child_ticket_id), HaloPsaCacheTags.Ticket(parent_ticket_id), HaloPsaCacheTags.Tickets],
                cancellationToken).ConfigureAwait(false);

            var readBack = await client.GetAsync<JsonElement>($"/api/Tickets/{child_ticket_id}", cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var actualParent = HaloPsaJson.Int(readBack, "parent_id");
            var applied = actualParent == parent_ticket_id;
            return ToJson(new {
                success = applied,
                child_ticket_id,
                parent_ticket_id,
                actual_parent_id = actualParent,
                verified_by_read_back = true,
                message = applied
                    ? $"Ticket {child_ticket_id} linked to parent ticket {parent_ticket_id}."
                    : $"HaloPSA accepted the update, but ticket {child_ticket_id} reports parent_id={actualParent?.ToString(CultureInfo.InvariantCulture) ?? "null"}."
            });
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA SLA definitions (/api/SLA, reference-cached) to inspect SLA IDs, workdays and response/fix tracking.")]
    public static Task<string> HalopsaListSlas(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(
                HaloPsaCacheTier.Reference, "/api/SLA", null, [HaloPsaCacheTags.Collection("SLA")], cancellationToken).ConfigureAwait(false);
            var rows = HaloPsaJson.Rows(data);
            var envelope = new JsonObject {
                ["count"] = rows.Count,
                ["slas"] = new JsonArray([.. rows.Select(r => JsonSerializer.SerializeToNode(TrimFields(r, SlaSummaryFields)))])
            };
            ApiRedactor.Redact(envelope);
            return ApiOutputLimiter.Render(envelope, "slas");
        }, cancellationToken);

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Create a HaloPSA calendar appointment. Defaults agent_id to the signed-in agent when omitted. Pass start_date and end_date as ISO 8601 UTC datetimes.")]
    public static Task<string> HalopsaCreateAppointment(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Appointment subject / title")] string subject,
        [Description("Start datetime in ISO 8601 UTC, e.g. 2026-12-14T16:00:00Z")] string start_date,
        [Description("End datetime in ISO 8601 UTC, e.g. 2026-12-14T17:00:00Z")] string end_date,
        [Description("Optional ticket ID to link")] int? ticket_id = null,
        [Description("Optional client ID")] int? client_id = null,
        [Description("Optional site ID")] int? site_id = null,
        [Description("Optional end user ID")] int? user_id = null,
        [Description("Agent ID; omit for the signed-in agent")] int? agent_id = null,
        [Description("Optional appointment notes")] string? note = null,
        [Description("Optional location")] string? location = null,
        [Description("Optional appointment type ID")] int? appointment_type_id = null,
        CancellationToken cancellationToken = default) {
        var cleanSubject = Blank(subject) ?? throw new ToolInputException("subject is required");
        if (!TryParseUtc(start_date, default, out var startUtc) || !TryParseUtc(end_date, default, out var endUtc)
            || string.IsNullOrWhiteSpace(start_date) || string.IsNullOrWhiteSpace(end_date)) {
            throw new ToolInputException("start_date and end_date must be ISO 8601 datetimes, e.g. 2026-12-14T16:00:00Z");
        }
        if (endUtc <= startUtc) {
            throw new ToolInputException("end_date must be after start_date");
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var resolvedAgent = agent_id ?? await SignedInAgent.IdAsync(client, cancellationToken).ConfigureAwait(false);
            var body = new Dictionary<string, object> {
                ["subject"] = cleanSubject,
                ["start_date"] = startUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["end_date"] = endUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            };
            SetIfPositive(body, "agent_id", resolvedAgent);
            SetIfPositive(body, "ticket_id", ticket_id);
            SetIfPositive(body, "client_id", client_id);
            SetIfPositive(body, "site_id", site_id);
            SetIfPositive(body, "user_id", user_id);
            SetIfPositive(body, "appointment_type_id", appointment_type_id);
            SetIfText(body, "note", note);
            SetIfText(body, "appointment_location", location);

            var saved = await client.PostAsync<JsonElement>("/api/Appointment", new[] { body }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var tags = new List<string> { HaloPsaCacheTags.Collection("Appointment") };
            if (ticket_id is > 0 and var tid) {
                tags.Add(HaloPsaCacheTags.Ticket(tid));
            }
            await client.InvalidateCacheAsync(tags, cancellationToken).ConfigureAwait(false);
            return RenderSavedEntity("appointment", saved);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Update an existing HaloPSA appointment by ID; only fields you pass are sent.")]
    public static Task<string> HalopsaUpdateAppointment(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Appointment ID")] int id,
        [Description("New subject")] string? subject = null,
        [Description("New start datetime (ISO 8601 UTC)")] string? start_date = null,
        [Description("New end datetime (ISO 8601 UTC)")] string? end_date = null,
        [Description("New agent ID")] int? agent_id = null,
        [Description("New linked ticket ID")] int? ticket_id = null,
        [Description("New notes")] string? note = null,
        [Description("New location")] string? location = null,
        [Description("Mark appointment complete (true/false)")] bool? complete_status = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        var body = new Dictionary<string, object> { ["id"] = id };
        SetIfText(body, "subject", subject);
        DateTime? parsedStart = null;
        DateTime? parsedEnd = null;
        if (!string.IsNullOrWhiteSpace(start_date)) {
            if (!TryParseUtc(start_date, default, out var s)) {
                throw new ToolInputException("start_date must be an ISO 8601 datetime");
            }
            parsedStart = s;
            body["start_date"] = s.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }
        if (!string.IsNullOrWhiteSpace(end_date)) {
            if (!TryParseUtc(end_date, default, out var e)) {
                throw new ToolInputException("end_date must be an ISO 8601 datetime");
            }
            parsedEnd = e;
            body["end_date"] = e.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }
        if (parsedStart is { } ps && parsedEnd is { } pe && pe <= ps) {
            throw new ToolInputException("end_date must be after start_date");
        }
        SetIfPositive(body, "agent_id", agent_id);
        SetIfPositive(body, "ticket_id", ticket_id);
        SetIfText(body, "note", note);
        SetIfText(body, "appointment_location", location);
        if (complete_status is { } complete) {
            body["complete_status"] = complete ? 1 : 0;
        }
        if (body.Count == 1) {
            throw new ToolInputException("provide at least one field to update");
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var saved = await client.PostAsync<JsonElement>("/api/Appointment", new[] { body }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await client.InvalidateCacheAsync(
                [HaloPsaCacheTags.Collection("Appointment"), HaloPsaCacheTags.Entity("Appointment", id)],
                cancellationToken).ConfigureAwait(false);
            return RenderSavedEntity("appointment", saved);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description("Delete a HaloPSA calendar appointment by ID.")]
    public static Task<string> HalopsaDeleteAppointment(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Appointment ID to delete")] int id,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            await client.DeleteAsync($"/api/Appointment/{id}", cancellationToken: cancellationToken).ConfigureAwait(false);
            await client.InvalidateCacheAsync(
                [HaloPsaCacheTags.Collection("Appointment"), HaloPsaCacheTags.Entity("Appointment", id)],
                cancellationToken).ConfigureAwait(false);
            return ToJson(new { success = true, deleted_id = id });
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Create a HaloPSA knowledge base article (/api/KBArticle). Requires a title (name) and at least one body field (description, resolution or notes).")]
    public static Task<string> HalopsaCreateKbArticle(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Article title")] string name,
        [Description("Problem / description body (plain text or HTML)")] string? description = null,
        [Description("Resolution steps (plain text or HTML)")] string? resolution = null,
        [Description("Internal notes")] string? notes = null,
        [Description("Article type (e.g. 0 = FAQ, 1 = KB article)")] int? type = null,
        [Description("Comma-separated search tags")] string? tags = null,
        [Description("Create as inactive/draft")] bool? inactive = null,
        CancellationToken cancellationToken = default) {
        var title = Blank(name) ?? throw new ToolInputException("name is required");
        if (Blank(description) is null && Blank(resolution) is null && Blank(notes) is null) {
            throw new ToolInputException("provide at least one of description, resolution or notes");
        }
        var body = new Dictionary<string, object> { ["name"] = title };
        SetIfText(body, "description", description);
        SetIfText(body, "resolution", resolution);
        SetIfText(body, "notes", notes);
        if (type is >= 0 and var t) {
            body["type"] = t;
        }
        SetIfText(body, "tag_string", tags);
        if (inactive is { } isInactive) {
            body["inactive"] = isInactive;
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var saved = await client.PostAsync<JsonElement>("/api/KBArticle", new[] { body }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await client.InvalidateCacheAsync([HaloPsaCacheTags.Collection("KBArticle")], cancellationToken).ConfigureAwait(false);
            return RenderSavedEntity("article", saved);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Update an existing HaloPSA knowledge base article by ID; only fields you pass are sent.")]
    public static Task<string> HalopsaUpdateKbArticle(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("KB article ID")] int id,
        [Description("New article title")] string? name = null,
        [Description("New description body")] string? description = null,
        [Description("New resolution body")] string? resolution = null,
        [Description("New internal notes")] string? notes = null,
        [Description("Comma-separated search tags")] string? tags = null,
        [Description("Set inactive (true/false)")] bool? inactive = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        var body = new Dictionary<string, object> { ["id"] = id };
        SetIfText(body, "name", name);
        SetIfText(body, "description", description);
        SetIfText(body, "resolution", resolution);
        SetIfText(body, "notes", notes);
        SetIfText(body, "tag_string", tags);
        if (inactive is { } isInactive) {
            body["inactive"] = isInactive;
        }
        if (body.Count == 1) {
            throw new ToolInputException("provide at least one field to update");
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var saved = await client.PostAsync<JsonElement>("/api/KBArticle", new[] { body }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await client.InvalidateCacheAsync(
                [HaloPsaCacheTags.Collection("KBArticle"), HaloPsaCacheTags.Entity("KBArticle", id)],
                cancellationToken).ConfigureAwait(false);
            return RenderSavedEntity("article", saved);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Create a HaloPSA asset (device/CI) for a client (/api/Asset).")]
    public static Task<string> HalopsaCreateAsset(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Asset type ID")] int assettype_id,
        [Description("Client ID")] int client_id,
        [Description("Primary asset identifier (inventory number / hostname / asset tag)")] string inventory_number,
        [Description("Optional site ID")] int? site_id = null,
        [Description("Optional asset status ID")] int? status_id = null,
        [Description("Optional secondary key field (e.g. serial number)")] string? key_field2 = null,
        [Description("Optional tertiary key field")] string? key_field3 = null,
        [Description("Optional asset notes")] string? notes = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(assettype_id, "assettype_id");
        RequirePositive(client_id, "client_id");
        var tag = Blank(inventory_number) ?? throw new ToolInputException("inventory_number is required");
        var body = new Dictionary<string, object> {
            ["assettype_id"] = assettype_id,
            ["client_id"] = client_id,
            ["inventory_number"] = tag
        };
        SetIfPositive(body, "site_id", site_id);
        SetIfPositive(body, "status_id", status_id);
        SetIfText(body, "key_field2", key_field2);
        SetIfText(body, "key_field3", key_field3);
        SetIfText(body, "notes", notes);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var saved = await client.PostAsync<JsonElement>("/api/Asset", new[] { body }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await client.InvalidateCacheAsync([HaloPsaCacheTags.Assets, HaloPsaCacheTags.Client(client_id)], cancellationToken)
                .ConfigureAwait(false);
            return RenderSavedEntity("asset", saved);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Update an existing HaloPSA asset by ID; only fields you pass are sent.")]
    public static Task<string> HalopsaUpdateAsset(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Asset ID")] int id,
        [Description("New inventory number / asset tag")] string? inventory_number = null,
        [Description("New client ID")] int? client_id = null,
        [Description("New site ID")] int? site_id = null,
        [Description("New asset status ID")] int? status_id = null,
        [Description("New secondary key field")] string? key_field2 = null,
        [Description("New tertiary key field")] string? key_field3 = null,
        [Description("New notes")] string? notes = null,
        [Description("Set inactive (true/false)")] bool? inactive = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        var body = new Dictionary<string, object> { ["id"] = id };
        SetIfText(body, "inventory_number", inventory_number);
        SetIfPositive(body, "client_id", client_id);
        SetIfPositive(body, "site_id", site_id);
        SetIfPositive(body, "status_id", status_id);
        SetIfText(body, "key_field2", key_field2);
        SetIfText(body, "key_field3", key_field3);
        SetIfText(body, "notes", notes);
        if (inactive is { } isInactive) {
            body["inactive"] = isInactive;
        }
        if (body.Count == 1) {
            throw new ToolInputException("provide at least one field to update");
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var saved = await client.PostAsync<JsonElement>("/api/Asset", new[] { body }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var tags = new List<string> { HaloPsaCacheTags.Asset(id), HaloPsaCacheTags.Assets };
            if (client_id is > 0 and var cid) {
                tags.Add(HaloPsaCacheTags.Client(cid));
            }
            await client.InvalidateCacheAsync(tags, cancellationToken).ConfigureAwait(false);
            return RenderSavedEntity("asset", saved);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Update an existing HaloPSA end user by ID; only fields you pass are sent.")]
    public static Task<string> HalopsaUpdateUser(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("End user ID")] int id,
        [Description("Full name")] string? name = null,
        [Description("First name")] string? first_name = null,
        [Description("Surname")] string? surname = null,
        [Description("Email address")] string? email = null,
        [Description("Client ID")] int? client_id = null,
        [Description("Site ID")] int? site_id = null,
        [Description("Phone number")] string? phone = null,
        [Description("Mobile number")] string? mobile = null,
        [Description("Job title")] string? job_title = null,
        [Description("Set inactive (true/false)")] bool? inactive = null,
        [Description("Mark as VIP / important contact (true/false)")] bool? is_important_contact = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        var body = new Dictionary<string, object> { ["id"] = id };
        SetIfText(body, "name", name);
        SetIfText(body, "firstname", first_name);
        SetIfText(body, "surname", surname);
        SetIfText(body, "emailaddress", email);
        SetIfPositive(body, "client_id", client_id);
        SetIfPositive(body, "site_id", site_id);
        SetIfText(body, "phonenumber", phone);
        SetIfText(body, "mobilenumber", mobile);
        SetIfText(body, "jobtitle", job_title);
        if (inactive is { } isInactive) {
            body["inactive"] = isInactive;
        }
        if (is_important_contact is { } vip) {
            body["isimportantcontact"] = vip;
        }
        if (body.Count == 1) {
            throw new ToolInputException("provide at least one field to update");
        }
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var saved = await client.PostAsync<JsonElement>("/api/Users", new[] { body }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var tags = new List<string> { HaloPsaCacheTags.User(id), HaloPsaCacheTags.Users };
            if (client_id is > 0 and var cid) {
                tags.Add(HaloPsaCacheTags.Client(cid));
            }
            await client.InvalidateCacheAsync(tags, cancellationToken).ConfigureAwait(false);
            return RenderSavedEntity("user", saved);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List recurring invoices (read-only). Filter by client, contract, search text or include_inactive.")]
    public static Task<string> HalopsaListRecurringInvoices(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Most recurring invoices to return (1-500, default 25)")] int limit = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Contract ID")] int? contract_id = null,
        [Description("Search text")] string? search = null,
        [Description("Include inactive recurring invoices")] bool include_inactive = false,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var parameters = Filters(("client_id", client_id), ("contract_id", contract_id));
            AddText(parameters, "search", search);
            if (include_inactive) {
                parameters["includeinactive"] = "true";
            }
            var page = (await HaloPsaPaging.FetchAsync(
                    client, HaloPsaCacheTier.List, "/api/RecurringInvoice", parameters, limit,
                    [HaloPsaCacheTags.Collection("RecurringInvoice")], cancellationToken).ConfigureAwait(false))
                .RecheckField("client_id", client_id)
                .RecheckField("contract_id", contract_id);
            return RenderRows("recurring_invoices", new PagedListResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck),
                RecurringInvoiceSummaryFields);
        }, cancellationToken);

    private static readonly Dictionary<string, string> InvestigationVerdicts = new(StringComparer.OrdinalIgnoreCase) {
        ["recommend_approve"] = "RECOMMEND APPROVE",
        ["recommend_deny"] = "RECOMMEND DENY",
        ["needs_review"] = "NEEDS REVIEW",
        ["informational"] = "INFORMATIONAL"
    };

    private static readonly HashSet<string> CheckStatuses = new(StringComparer.OrdinalIgnoreCase) {
        "pass", "fail", "warn", "info", "skipped"
    };

    internal sealed record InvestigationCheck(string Name, string Status, string? Detail);

    [McpServerTool(ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Post a structured, HTML-encoded, private non-emailing investigation brief to a HaloPSA ticket without changing its status. " +
                 "Designed for external skills and AI runners to leave auditable verdicts, checks and recommended next steps for a technician. " +
                 "Pass event_id (e.g. a CloudEvent id) to prevent duplicate posts on retry.")]
    public static Task<string> HalopsaPostInvestigationNote(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        WorkflowOptions workflowOptions,
        [Description("HaloPSA ticket ID")] int ticket_id,
        [Description("Skill or investigation name (1-120 characters)")] string skill,
        [Description("Verdict: recommend_approve, recommend_deny, needs_review, or informational")] string verdict,
        [Description("Concise plain-text summary of findings (1-4000 characters)")] string summary,
        [Description("Optional JSON array of check objects: [{\"name\":\"...\",\"status\":\"pass|fail|warn|info|skipped\",\"detail\":\"...\"}] (max 30)")] string? checks_json = null,
        [Description("Optional JSON array of recommended next-step strings (max 20)")] string? recommended_actions_json = null,
        [Description("Private-note action outcome ID; omit to fall back to HALOPSA_WORKFLOW_NOTE_OUTCOME_ID")] int? outcome_id = null,
        [Description("Optional idempotency marker (e.g. CloudEvent id); if a private note on the ticket already carries this ref, no duplicate is posted")] string? event_id = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(ticket_id, "ticket_id");
        var cleanSkill = SanitizeSingleLine(skill, "skill", 120);
        var cleanVerdictKey = Blank(verdict)?.ToLowerInvariant() ?? "";
        if (!InvestigationVerdicts.TryGetValue(cleanVerdictKey, out var verdictLabel)) {
            throw new ToolInputException("verdict must be one of recommend_approve, recommend_deny, needs_review, or informational");
        }
        var cleanSummary = Blank(summary) ?? throw new ToolInputException("summary is required");
        if (cleanSummary.Length > 4000) {
            throw new ToolInputException("summary must be at most 4000 characters");
        }
        var checks = ParseInvestigationChecks(checks_json);
        var actions = ParseRecommendedActions(recommended_actions_json);
        var cleanEventId = Blank(event_id) is { } eid ? SanitizeSingleLine(eid, "event_id", 120) : null;

        var resolvedOutcome = ResolvePrivateNoteOutcome(outcome_id, workflowOptions);
        var noteHtml = RenderInvestigationNoteHtml(cleanSkill, verdictLabel, cleanSummary, checks, actions, cleanEventId);

        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            if (cleanEventId is not null) {
                var marker = "Investigation ref: " + cleanEventId;
                var recent = await client.GetAsync<JsonElement>("/api/Actions", new Dictionary<string, string> {
                    ["ticket_id"] = ticket_id.ToString(CultureInfo.InvariantCulture),
                    ["count"] = "50"
                }, cancellationToken).ConfigureAwait(false);
                var duplicateId = HaloPsaJson.Rows(recent)
                    .Where(a => WorkflowNotes.Text(a).Contains(marker, StringComparison.Ordinal))
                    .Select(a => HaloPsaJson.Int(a, "id"))
                    .FirstOrDefault(id => id is > 0);
                if (duplicateId is { } existingId) {
                    return ToJson(new {
                        posted = false,
                        duplicate = true,
                        ticket_id,
                        existing_action_id = existingId,
                        skill = cleanSkill,
                        verdict = cleanVerdictKey,
                        event_id = cleanEventId
                    });
                }
            }

            var result = await AddActionCommandHandler.ApplyAsync(client, new AddActionCommand(
                TicketId: ticket_id,
                OutcomeId: resolvedOutcome,
                Note: noteHtml,
                NewStatusId: null,
                HiddenFromUser: true,
                SendEmail: false), cancellationToken).ConfigureAwait(false);

            await client.InvalidateCacheAsync([HaloPsaCacheTags.Ticket(ticket_id), HaloPsaCacheTags.Tickets], cancellationToken)
                .ConfigureAwait(false);

            var actionId = HaloPsaJson.First(result.Data) is { } created ? HaloPsaJson.Int(created, "id") : null;
            return ToJson(new {
                posted = true,
                duplicate = false,
                ticket_id,
                action_id = actionId,
                outcome_id = resolvedOutcome,
                skill = cleanSkill,
                verdict = cleanVerdictKey,
                checks_count = checks.Count,
                recommended_actions_count = actions.Count,
                event_id = cleanEventId,
                hidden_from_user = true,
                email_sent = false
            });
        }, cancellationToken);
    }

    private static int ResolvePrivateNoteOutcome(int? outcomeId, WorkflowOptions workflowOptions) {
        if (outcomeId is { } provided) {
            if (provided <= 0) {
                throw new ToolInputException("outcome_id must be a positive integer");
            }
            return provided;
        }
        if (workflowOptions.NoteOutcomeId > 0) {
            return workflowOptions.NoteOutcomeId;
        }
        var envRaw = Environment.GetEnvironmentVariable(WorkflowOptions.NoteOutcomeEnv);
        if (int.TryParse(envRaw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var envId) && envId > 0) {
            return envId;
        }
        throw new ToolInputException(
            $"outcome_id is required (or set {WorkflowOptions.NoteOutcomeEnv}); find private-note outcomes with halopsa_list_lookups kind=outcome.");
    }

    private static List<InvestigationCheck> ParseInvestigationChecks(string? checksJson) {
        if (string.IsNullOrWhiteSpace(checksJson)) {
            return [];
        }
        JsonDocument doc;
        try {
            doc = JsonDocument.Parse(checksJson);
        } catch (JsonException) {
            throw new ToolInputException("checks_json must be a valid JSON array of {name, status, detail?} objects");
        }
        using (doc) {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) {
                throw new ToolInputException("checks_json must be a JSON array");
            }
            if (doc.RootElement.GetArrayLength() > 30) {
                throw new ToolInputException("checks_json can contain at most 30 checks");
            }
            var list = new List<InvestigationCheck>();
            foreach (var item in doc.RootElement.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.Object) {
                    throw new ToolInputException("each entry in checks_json must be a JSON object");
                }
                var name = HaloPsaJson.String(item, "name");
                var status = HaloPsaJson.String(item, "status")?.Trim().ToLowerInvariant();
                var detail = HaloPsaJson.String(item, "detail");
                if (string.IsNullOrWhiteSpace(name) || name.Length > 200) {
                    throw new ToolInputException("each check in checks_json must have a non-empty name (max 200 chars)");
                }
                if (status is null || !CheckStatuses.Contains(status)) {
                    throw new ToolInputException("each check status must be one of pass, fail, warn, info, or skipped");
                }
                if (detail is { Length: > 1000 }) {
                    throw new ToolInputException("each check detail must be at most 1000 characters");
                }
                list.Add(new InvestigationCheck(name.Trim(), status, Blank(detail)));
            }
            return list;
        }
    }

    private static List<string> ParseRecommendedActions(string? actionsJson) {
        if (string.IsNullOrWhiteSpace(actionsJson)) {
            return [];
        }
        JsonDocument doc;
        try {
            doc = JsonDocument.Parse(actionsJson);
        } catch (JsonException) {
            throw new ToolInputException("recommended_actions_json must be a valid JSON array of strings");
        }
        using (doc) {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) {
                throw new ToolInputException("recommended_actions_json must be a JSON array");
            }
            if (doc.RootElement.GetArrayLength() > 20) {
                throw new ToolInputException("recommended_actions_json can contain at most 20 items");
            }
            var list = new List<string>();
            foreach (var item in doc.RootElement.EnumerateArray()) {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())) {
                    throw new ToolInputException("every entry in recommended_actions_json must be a non-empty string");
                }
                var text = item.GetString()!.Trim();
                if (text.Length > 500) {
                    throw new ToolInputException("each recommended action must be at most 500 characters");
                }
                list.Add(text);
            }
            return list;
        }
    }

    internal static string RenderInvestigationNoteHtml(
        string skill,
        string verdictLabel,
        string summary,
        IReadOnlyList<InvestigationCheck> checks,
        IReadOnlyList<string> recommendedActions,
        string? eventId) {
        var html = new StringBuilder(512);
        html.Append("<p><strong>Investigation: ").Append(WebUtility.HtmlEncode(skill))
            .Append("</strong> &mdash; <strong>").Append(WebUtility.HtmlEncode(verdictLabel))
            .Append("</strong></p>");
        html.Append("<p>").Append(EncodeParagraphs(summary)).Append("</p>");
        if (checks.Count > 0) {
            html.Append("<p><strong>Checks</strong></p><ul>");
            foreach (var check in checks) {
                html.Append("<li><strong>[").Append(WebUtility.HtmlEncode(check.Status.ToUpperInvariant())).Append("] ")
                    .Append(WebUtility.HtmlEncode(check.Name)).Append("</strong>");
                if (check.Detail is not null) {
                    html.Append(": ").Append(EncodeParagraphs(check.Detail));
                }
                html.Append("</li>");
            }
            html.Append("</ul>");
        }
        if (recommendedActions.Count > 0) {
            html.Append("<p><strong>Recommended Next Steps</strong></p><ul>");
            foreach (var step in recommendedActions) {
                html.Append("<li>").Append(EncodeParagraphs(step)).Append("</li>");
            }
            html.Append("</ul>");
        }
        if (eventId is not null) {
            html.Append("<p><small>Investigation ref: ").Append(WebUtility.HtmlEncode(eventId)).Append("</small></p>");
        }
        return html.ToString();
    }

    private static string EncodeParagraphs(string text) =>
        string.Join("<br>", text.Split('\n').Select(l => WebUtility.HtmlEncode(l.TrimEnd('\r'))));

    private static void RequirePositive(int value, string name) {
        if (value <= 0) {
            throw new ToolInputException($"{name} must be a positive integer");
        }
    }

    private static void SetIfPositive(Dictionary<string, object> target, string key, int? value) {
        if (value is > 0 and var positive) {
            target[key] = positive;
        }
    }

    private static void SetIfText(Dictionary<string, object> target, string key, string? value) {
        if (Blank(value) is { } text) {
            target[key] = text;
        }
    }

    private static string RenderSavedEntity(string key, JsonElement saved) {
        var first = HaloPsaJson.First(saved) ?? saved;
        var node = JsonSerializer.SerializeToNode(first);
        ApiRedactor.Redact(node);
        return ApiOutputLimiter.Render(new JsonObject {
            ["success"] = true,
            ["id"] = HaloPsaJson.Int(first, "id"),
            [key] = node
        }, key);
    }
}
