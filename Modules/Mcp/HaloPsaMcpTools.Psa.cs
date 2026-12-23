using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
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
            SetIfText(body, "appointment_location_free_text", location);

            var saved = await client.PostAsync<JsonElement>("/api/Appointment", new[] { body }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var tags = new List<string> { HaloPsaCacheTags.Collection("Appointment") };
            if (ticket_id is > 0 and var tid) {
                tags.Add(HaloPsaCacheTags.Ticket(tid));
            }
            await client.InvalidateCacheAsync(tags, cancellationToken).ConfigureAwait(false);
            return await RenderVerifiedAsync(client, "appointment", "/api/Appointment", body, saved, cancellationToken).ConfigureAwait(false);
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
        SetIfText(body, "appointment_location_free_text", location);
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
            return await RenderVerifiedAsync(client, "appointment", "/api/Appointment", body, saved, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description("Delete a HaloPSA calendar appointment by ID. " + DeleteConfirmationNote)]
    public static Task<string> HalopsaDeleteAppointment(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        ApiConfirmationTokens confirmationTokens,
        [Description("Appointment ID to delete")] int id,
        [Description("true to delete with confirmation_token; omit or false to preview only")] bool confirm = false,
        [Description("Token from a previous preview, when the client can't ask the user")] string? confirmation_token = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default) {
        RequirePositive(id, "id");
        return WithClient(clientFactory, httpContextAccessor, appConfig, client => ConfirmDeleteAsync(
            client, server, policy, confirmationTokens, $"/api/Appointment/{id}", confirm, confirmation_token, async () => {
                await client.DeleteAsync($"/api/Appointment/{id}", cancellationToken: cancellationToken).ConfigureAwait(false);
                await client.InvalidateCacheAsync(
                    [HaloPsaCacheTags.Collection("Appointment"), HaloPsaCacheTags.Entity("Appointment", id)],
                    cancellationToken).ConfigureAwait(false);
                return ToJson(new { success = true, deleted_id = id });
            }, cancellationToken), cancellationToken);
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
            return await RenderVerifiedAsync(client, "article", "/api/KBArticle", body, saved, cancellationToken).ConfigureAwait(false);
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
            return await RenderVerifiedAsync(client, "article", "/api/KBArticle", body, saved, cancellationToken).ConfigureAwait(false);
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
            return await RenderVerifiedAsync(client, "asset", "/api/Asset", body, saved, cancellationToken).ConfigureAwait(false);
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
            return await RenderVerifiedAsync(client, "asset", "/api/Asset", body, saved, cancellationToken).ConfigureAwait(false);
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
            return await RenderVerifiedAsync(client, "user", "/api/Users", body, saved, cancellationToken).ConfigureAwait(false);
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

    private static async Task<string> RenderVerifiedAsync(
        HaloPsaClient client, string key, string endpoint, Dictionary<string, object> sent, JsonElement saved, CancellationToken cancellationToken) {
        var id = HaloPsaJson.Int(HaloPsaJson.First(saved) ?? saved, "id");
        var readBack = await WriteReadBack.CheckAsync(client, endpoint, id, sent, cancellationToken).ConfigureAwait(false);
        return RenderSavedEntity(key, saved, readBack);
    }

    private static string RenderSavedEntity(string key, JsonElement saved, WriteReadBack readBack) {
        var first = HaloPsaJson.First(saved) ?? saved;
        var node = JsonSerializer.SerializeToNode(first);
        ApiRedactor.Redact(node);
        if (node is JsonObject record) {
            foreach (var (name, value) in record.ToList()) {
                if (value is JsonObject linked && linked["id"] is { } id && (linked["summary"] ?? linked["name"]) is { } label) {
                    record[name] = new JsonObject { ["id"] = id.DeepClone(), [linked.ContainsKey("summary") ? "summary" : "name"] = label.DeepClone() };
                }
            }
        }
        return ApiOutputLimiter.Render(new JsonObject {
            ["success"] = !readBack.HasMismatch,
            ["id"] = HaloPsaJson.Int(first, "id"),
            ["read_back"] = readBack.ToJson(),
            [key] = node
        }, key);
    }
}
