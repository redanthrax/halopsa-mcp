using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    /// <summary>HaloPSA's built-in lookup lists that ticket impact and urgency values come from.</summary>
    internal const int ImpactLookupId = 12;
    internal const int UrgencyLookupId = 27;
    private const int MaxFieldGroups = 10;

    private sealed record LookupKind(string Endpoint, string[] Fields, string? Tag, string? Note);

    private static readonly Dictionary<string, LookupKind> LookupKinds = new(StringComparer.OrdinalIgnoreCase) {
        ["status"] = new("/api/Status",
            ["id", "name", "shortname", "type", "colour", "sequence", "slaaction", "statuschangeto", "statuschangetoname",
             "statusnochangehours", "useworkinghours", "statusemailid", "statusemailname", "statusemailfreqdays"],
            HaloPsaCacheTags.Collection("Status"),
            "statusnochangehours/statuschangeto: after that many hours unchanged the ticket moves to statuschangeto " +
            "(how auto-close works); slaaction says whether the status holds the SLA; statusemailfreqdays repeats a reminder email."),
        ["ticket_type"] = new("/api/TicketType",
            ["id", "name", "group_id", "group_name", "itil_type", "itil_type_name", "visible", "use", "agentscanselect", "enduserscanselect"],
            HaloPsaCacheTags.RequestTypes, "halopsa_get_ticket_type shows a type's form fields and which its form marks mandatory."),
        ["outcome"] = new("/api/Outcome", HaloPsaMcpConstants.OutcomeSummaryFields, HaloPsaCacheTags.Collection("Outcome"),
            "newstatus is the status an outcome sets by default; halopsa_add_action always sends new_status, so it applies only when passed."),
        ["category"] = new("/api/Category",
            ["id", "value", "category_name", "type_id", "sla_id", "priority_id", "level1", "level2", "level3"],
            HaloPsaCacheTags.Collection("Category"), "category_N fields take the value text (levels joined with '>'), not the id."),
        ["priority"] = new("/api/Priority",
            ["id", "priorityid", "name", "slaid", "sla_name", "responsetime", "responseunits", "fixtime", "fixunits", "ishidden"],
            HaloPsaCacheTags.Collection("Priority"), "Priorities are per SLA: priority_id on a ticket means priorityid within the ticket's SLA."),
        ["team"] = new("/api/Team", ["id", "name", "department_id", "department_name", "inactive", "disabled"], HaloPsaCacheTags.Collection("Team"),
            "Assign a team by name (the team field)."),
        ["lookup"] = new("/api/Lookup", ["id", "name", "lookupid", "inactive", "sequence", "value2", "value3"], HaloPsaCacheTags.Collection("Lookup"), null),
    };

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA values for ticket fields by kind: status (with auto-close and SLA-hold settings), ticket_type " +
                 "(alias request_type), outcome (with each one's default status and email), category (list 1-4; values are text), " +
                 "priority (per SLA), impact, urgency, team, or lookup (any lookup list by lookup_id).")]
    public static Task<string> HalopsaListLookups(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("status, ticket_type, request_type, outcome, category, priority, impact, urgency, team or lookup")] string kind,
        [Description("category: which category list, 1-4, the same number as category_1..category_4 on tickets and actions (default 1)")] int? list = null,
        [Description("priority: only this SLA's priorities")] int? sla_id = null,
        [Description("status, outcome: only those for this ticket type")] int? ticket_type_id = null,
        [Description("lookup: the lookup list ID")] int? lookup_id = null,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig,
            client => RenderLookupsAsync(client, kind, list, sla_id, ticket_type_id, lookup_id, cancellationToken), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a HaloPSA ticket type with its new-ticket form for agents: each field's name, label, type, whether it's " +
                 "marked mandatory on the form, which halopsa_create_ticket parameter sets it, and choice values; field groups are expanded. " +
                 "Call before halopsa_create_ticket when a tenant refuses tickets for missing fields.")]
    public static Task<string> HalopsaGetTicketType(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Ticket type ID (halopsa_list_lookups kind=ticket_type)")] int id,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, client => RenderTicketTypeAsync(client, id, cancellationToken), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a HaloPSA outcome: its default status and email, and the action fields it shows to agents, with which are " +
                 "marked mandatory on the agent form, and the halopsa_add_action parameter that sets each. Call before halopsa_add_action with an outcome that " +
                 "needs fields such as a resolution category.")]
    public static Task<string> HalopsaGetOutcome(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Outcome ID (halopsa_list_lookups kind=outcome)")] int id,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, client => RenderOutcomeAsync(client, id, cancellationToken), cancellationToken);

    internal static async Task<string> RenderLookupsAsync(
        HaloPsaClient client, string? kind, int? list, int? slaId, int? ticketTypeId, int? lookupId, CancellationToken cancellationToken) {
        var name = (kind ?? "").Trim().ToLowerInvariant() switch {
            "request_type" or "requesttype" or "tickettype" or "ticket_types" => "ticket_type",
            "statuses" => "status",
            "outcomes" => "outcome",
            "categories" => "category",
            var other => other
        };
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        void Set(string key, int? value) {
            if (value is { } v) {
                parameters[key] = v.ToString(CultureInfo.InvariantCulture);
            }
        }
        LookupKind spec;
        switch (name) {
            case "impact" or "urgency":
                spec = LookupKinds["lookup"] with {
                    Note = $"HaloPSA's {name} list (lookup {(name == "impact" ? ImpactLookupId : UrgencyLookupId)}); pass the id as {name}."
                };
                Set("lookupid", name == "impact" ? ImpactLookupId : UrgencyLookupId);
                break;
            case "lookup":
                spec = LookupKinds[name];
                Set("lookupid", lookupId ?? throw new ToolInputException("kind=lookup needs lookup_id"));
                break;
            case "category":
                spec = LookupKinds[name];
                Set("type_id", list is null or (>= 1 and <= 4) ? list ?? 1 : throw new ToolInputException("list must be 1-4"));
                break;
            case "status":
                spec = LookupKinds[name];
                parameters["type"] = "0";
                Set("tickettype_id", ticketTypeId);
                break;
            case "outcome":
                spec = LookupKinds[name];
                Set("tickettype_id", ticketTypeId);
                break;
            case "priority":
                spec = LookupKinds[name];
                Set("slaid", slaId);
                break;
            default:
                spec = LookupKinds.TryGetValue(name, out var found)
                    ? found
                    : throw new ToolInputException(
                        "kind must be one of: status, ticket_type, request_type, outcome, category, priority, impact, urgency, team, lookup");
                break;
        }

        var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, spec.Endpoint, parameters,
            spec.Tag is { } tag ? [tag] : [], cancellationToken).ConfigureAwait(false);
        var rows = HaloPsaJson.Rows(data);
        var envelope = new JsonObject { ["kind"] = name, ["count"] = rows.Count };
        if (spec.Note is { } note) {
            envelope["note"] = note;
        }
        envelope["values"] = new JsonArray([.. rows.Select(r => JsonSerializer.SerializeToNode(TrimFields(r, spec.Fields)))]);
        return ApiOutputLimiter.Render(envelope, "values");
}

    internal static async Task<IReadOnlyList<string>> CategoryValuesAsync(HaloPsaClient client, int list, CancellationToken cancellationToken) {
        var spec = LookupKinds["category"];
        var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, spec.Endpoint,
            new Dictionary<string, string> { ["type_id"] = list.ToString(CultureInfo.InvariantCulture) }, [spec.Tag!], cancellationToken)
            .ConfigureAwait(false);
        return [.. HaloPsaJson.Rows(data)
            .Select(r => Blank(HaloPsaJson.String(r, "value")) ?? Blank(HaloPsaJson.String(r, "category_name")))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)];
    }

    internal static async Task<IReadOnlyList<string>> TeamValuesAsync(HaloPsaClient client, CancellationToken cancellationToken) {
        var spec = LookupKinds["team"];
        var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, spec.Endpoint, [], [spec.Tag!], cancellationToken)
            .ConfigureAwait(false);
        return [.. HaloPsaJson.Rows(data)
            .Where(r => HaloPsaJson.Bool(r, "inactive") != true && HaloPsaJson.Bool(r, "disabled") != true)
            .Select(r => Blank(HaloPsaJson.String(r, "name")))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)];
    }

    internal static async Task<string> RenderTicketTypeAsync(HaloPsaClient client, int id, CancellationToken cancellationToken) {
        var type = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, $"/api/TicketType/{id}",
            new Dictionary<string, string> { ["includedetails"] = "true", ["isnewticket"] = "true" }, [HaloPsaCacheTags.RequestType(id)],
            cancellationToken)
            .ConfigureAwait(false);
        var fields = type.TryGetProperty("fields", out var f) && f.ValueKind == JsonValueKind.Array ? f.EnumerateArray().ToList() : [];
        var groups = fields.Where(x => HaloPsaJson.Int(x, "fieldid") is null or 0 && HaloPsaJson.Int(x, "groupid") is > 0)
            .Select(x => HaloPsaJson.Int(x, "groupid")!.Value).Distinct().Take(MaxFieldGroups).ToList();
        var groupNodes = await Task.WhenAll(groups.Select(async groupId => {
            var node = new JsonObject { ["group_id"] = groupId };
            try {
                var group = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference, $"/api/FieldGroup/{groupId}",
                    new Dictionary<string, string> { ["includedetails"] = "true" }, [HaloPsaCacheTags.Entity("FieldGroup", groupId)],
                    cancellationToken).ConfigureAwait(false);
                node["name"] = HaloPsaJson.String(group, "name");
                node["fields"] = FormFields(group.TryGetProperty("fields", out var gf) && gf.ValueKind == JsonValueKind.Array
                    ? gf.EnumerateArray() : []);
            } catch (HaloPsaApiException ex) {
                node["error"] = ex.Message;
            }
            return node;
        })).ConfigureAwait(false);

        var envelope = new JsonObject {
            ["id"] = HaloPsaJson.Int(type, "id") ?? id,
            ["name"] = HaloPsaJson.String(type, "name"),
            ["allow_attachments"] = HaloPsaJson.Bool(type, "allowattachments"),
            ["default_status_id"] = HaloPsaJson.Int(type, "status_id") ?? HaloPsaJson.Int(type, "default_status"),
            ["note"] = "mandatory_on_form is the agent new-ticket form setting (3) or the field's own mandatory flag; the API doesn't always enforce it. " +
                       "Set categories as text from halopsa_list_lookups kind=category, impact and urgency as ids from kind=impact/urgency.",
            ["fields"] = FormFields(fields.Where(x => HaloPsaJson.Int(x, "fieldid") is > 0)),
        };
        if (groupNodes.Length > 0) {
            envelope["field_groups"] = new JsonArray([.. groupNodes]);
        }
        var restrictions = new JsonObject();
        foreach (var n in Enumerable.Range(1, 4).Where(n => HaloPsaJson.Bool(type, $"allowall_category{n}") == false)) {
            restrictions[$"category_{n}"] = type.TryGetProperty($"allowed_category{n}", out var allowed)
                ? JsonSerializer.SerializeToNode(allowed) : null;
        }
        if (restrictions.Count > 0) {
            envelope["category_restrictions"] = restrictions;
        }
        return ApiOutputLimiter.Render(envelope, "fields");
}

    internal static async Task<string> RenderOutcomeAsync(HaloPsaClient client, int id, CancellationToken cancellationToken) {
        var outcome = await OutcomeFields.LoadAsync(client, id, cancellationToken).ConfigureAwait(false)
            ?? throw new ToolInputException($"Outcome {id} couldn't be read from HaloPSA.");
        var envelope = new JsonObject {
            ["id"] = HaloPsaJson.Int(outcome, "id") ?? id,
            ["outcome"] = HaloPsaJson.String(outcome, "outcome") ?? HaloPsaJson.String(outcome, "name"),
            ["buttonname"] = HaloPsaJson.String(outcome, "buttonname"),
            ["default_status_id"] = HaloPsaJson.Int(outcome, "newstatus"),
            ["default_status_name"] = HaloPsaJson.String(outcome, "newstatus_name"),
            ["sendemail"] = HaloPsaJson.Bool(outcome, "sendemail"),
            ["hiddenfromuser"] = HaloPsaJson.Bool(outcome, "hiddenfromuser"),
            ["note"] = "mandatory_on_form is the outcome's agent form setting; HaloPSA's API doesn't always enforce it (it may store a default). " +
                       "halopsa_add_action always sends new_status and sendemail, so the defaults apply only when passed.",
            ["fields"] = new JsonArray([.. OutcomeFields.Read(outcome).Select(f => (JsonNode)new JsonObject {
                ["label"] = f.Label,
                ["action_field"] = f.ActionField,
                ["parameter"] = f.Parameter,
                ["mandatory_on_form"] = f.MandatoryOnForm,
                ["shown"] = f.Shown
            })])
        };
        return ApiOutputLimiter.Render(envelope, "fields");
}

    private static JsonArray FormFields(IEnumerable<JsonElement> fields) =>
        new([.. fields.Select(field => {
            var info = field.TryGetProperty("fieldinfo", out var fi) && fi.ValueKind == JsonValueKind.Object ? fi : default;
            var name = (info.ValueKind == JsonValueKind.Object ? HaloPsaJson.String(info, "name") : null) ?? HaloPsaJson.String(field, "fieldname");
            var techNew = HaloPsaJson.Int(field, "technew");
            var node = new JsonObject {
                ["field_id"] = HaloPsaJson.Int(field, "fieldid"),
                ["name"] = name,
                ["label"] = info.ValueKind == JsonValueKind.Object ? HaloPsaJson.String(info, "label") : null,
                ["type"] = info.ValueKind == JsonValueKind.Object ? HaloPsaJson.Int(info, "type") : null,
                ["mandatory_on_form"] = techNew == OutcomeFields.MandatoryFlag || (info.ValueKind == JsonValueKind.Object && HaloPsaJson.Bool(info, "mandatory") == true),
                ["shown"] = techNew is null or > 0,
                ["parameter"] = CreateTicketParameter(HaloPsaJson.Int(field, "fieldid"), name, info)
            };
            if (info.ValueKind == JsonValueKind.Object && info.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array) {
                node["values"] = new JsonArray([.. values.EnumerateArray().Take(50).Select(v => (JsonNode)new JsonObject {
                    ["id"] = v.TryGetProperty("id", out var vid) ? JsonSerializer.SerializeToNode(vid) : null,
                    ["name"] = HaloPsaJson.String(v, "name")
                })]);
            }
            return (JsonNode)node;
        })]);

    private static string? CreateTicketParameter(int? fieldId, string? name, JsonElement info) {
        var lower = name?.ToLowerInvariant() ?? "";
        if (lower.StartsWith("category", StringComparison.Ordinal)
            && int.TryParse(lower["category".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 2 and <= 5) {
            return $"category_{n - 1}";
        }
        return fieldId switch {
            27 => "impact",
            28 => "urgency",
            _ when info.ValueKind == JsonValueKind.Object && HaloPsaJson.Bool(info, "custom") == true =>
                $"custom_fields (id {HaloPsaJson.Int(info, "id")})",
            _ => lower switch {
                "symptom" or "summary" => "summary",
                "details" or "symptom2" => "details",
                "user" or "userid" or "user_id" => "user_id",
                "area" or "client" or "client_id" => "client_id",
                "site" or "sitenumber" or "site_id" => "site_id",
                "priority" or "seriousness" => "priority_id",
                "team" or "sectio_" => "team",
                "agent" or "assignedtoint" => "agent_id",
                _ => null
            }
        };
    }
}
