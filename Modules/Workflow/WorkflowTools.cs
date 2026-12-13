using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Workflow;

internal enum FieldKind {
    Integer,
    String,
    Boolean,
    Object
}

internal sealed record FieldSpec(string Name, FieldKind Kind, string Description) {
    public bool Required { get; init; }
    public int Min { get; init; } = 1;
    public int Max { get; init; } = int.MaxValue;
    public IReadOnlyList<string>? Values { get; init; }
    public IReadOnlyList<FieldSpec> Children { get; init; } = [];
}

internal sealed record WorkflowToolSpec(string Name, string Description, IReadOnlyList<FieldSpec> Fields) {
    public JsonObject Properties() => new([.. Fields.Select(f => KeyValuePair.Create(f.Name, (JsonNode?)Schema(f)))]);

    public IReadOnlyList<string> RequiredFields => [.. Fields.Where(f => f.Required).Select(f => f.Name)];

    public (JsonObject? Input, string? Error) Validate(JsonElement input) {
        if (input.ValueKind != JsonValueKind.Object) {
            return (null, "input must be a JSON object");
        }
        var errors = new List<string>();
        var result = ValidateObject(input, Fields, "", errors);
        return errors.Count == 0 ? (result, null) : (null, string.Join("; ", errors));
    }

    private static JsonObject Schema(FieldSpec field) {
        var node = new JsonObject {
            ["type"] = field.Kind switch {
                FieldKind.Integer => "integer",
                FieldKind.String => "string",
                FieldKind.Boolean => "boolean",
                _ => "object"
            },
            ["description"] = field.Description
        };
        switch (field.Kind) {
            case FieldKind.Integer:
                node["minimum"] = field.Min;
                if (field.Max != int.MaxValue) {
                    node["maximum"] = field.Max;
                }
                break;
            case FieldKind.String when field.Values is { } values:
                node["enum"] = new JsonArray([.. values.Select(v => (JsonNode)v)]);
                break;
            case FieldKind.String:
                node["maxLength"] = field.Max;
                break;
            case FieldKind.Boolean:
                break;
            default:
                node["properties"] = new JsonObject([.. field.Children.Select(c => KeyValuePair.Create(c.Name, (JsonNode?)Schema(c)))]);
                node["additionalProperties"] = false;
                break;
        }
        return node;
    }

    private static JsonObject ValidateObject(JsonElement input, IReadOnlyList<FieldSpec> fields, string prefix, List<string> errors) {
        var result = new JsonObject();
        errors.AddRange(input.EnumerateObject().Where(p => !fields.Any(f => f.Name == p.Name)).Select(p => $"unknown field '{prefix}{p.Name}'"));
        errors.AddRange(fields.Where(f => f.Required && !Present(input, f.Name)).Select(f => $"'{prefix}{f.Name}' is required"));
        foreach (var field in fields.Where(f => Present(input, f.Name))) {
            var value = input.GetProperty(field.Name);
            var name = prefix + field.Name;
            switch (field.Kind) {
                case FieldKind.Integer when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && Math.Clamp(n, field.Min, field.Max) == n:
                    result[field.Name] = n;
                    break;
                case FieldKind.Integer:
                    errors.Add($"'{name}' must be an integer from {field.Min} to {field.Max}");
                    break;
                case FieldKind.String when value.ValueKind == JsonValueKind.String && Accepts(field, value.GetString()!):
                    result[field.Name] = value.GetString()!.Trim();
                    break;
                case FieldKind.String:
                    errors.Add(field.Values is { } values
                        ? $"'{name}' must be one of {string.Join(", ", values)}"
                        : $"'{name}' must be a non-empty string of at most {field.Max} characters");
                    break;
                case FieldKind.Boolean when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    result[field.Name] = value.GetBoolean();
                    break;
                case FieldKind.Boolean:
                    errors.Add($"'{name}' must be true or false");
                    break;
                case FieldKind.Object when value.ValueKind == JsonValueKind.Object:
                    result[field.Name] = ValidateObject(value, field.Children, name + ".", errors);
                    break;
                default:
                    errors.Add($"'{name}' must be an object");
                    break;
            }
        }
        return result;
    }

    private static bool Present(JsonElement input, string name) =>
        input.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    private static bool Accepts(FieldSpec field, string value) =>
        field.Values is { } values
            ? values.Contains(value.Trim(), StringComparer.Ordinal)
            : value.Trim().Length > 0 && value.Length <= field.Max;
}

internal static class WorkflowTools {
    internal const string Propose = "propose_changes";
    internal const string SearchKb = "search_kb";
    internal const string GetKbArticle = "get_kb_article";
    internal const string ListRelatedTickets = "list_related_tickets";
    internal const int MaxNoteChars = 4_000;
    internal const int MaxOutputChars = 30_000;

    internal static readonly string[] KbTools = [SearchKb, GetKbArticle];
    private static readonly string[] LookupKinds = ["status", "ticket_type", "outcome", "category", "priority", "team", "impact", "urgency"];
    private static readonly string[] RelatedScopes = ["client", "user"];

    private static string CategoryDescription(int n) =>
        $"A value from HaloPSA's category list {n}, exactly as list_lookups kind=category list={n} returns it. Each category_N is a " +
        "separate list; a nested category is one value with levels joined by '>' (e.g. 'Parent>Child') in this one field, never split " +
        "across category fields. Values not in the list are rejected with the closest matches.";

    internal static readonly IReadOnlyList<FieldSpec> ChangeFields = [
        new("category_1", FieldKind.String, CategoryDescription(1)) { Max = 200 },
        new("category_2", FieldKind.String, CategoryDescription(2)) { Max = 200 },
        new("category_3", FieldKind.String, CategoryDescription(3)) { Max = 200 },
        new("category_4", FieldKind.String, CategoryDescription(4)) { Max = 200 },
        new("priority_id", FieldKind.Integer, "Priority id (list_lookups kind=priority)"),
        new("team", FieldKind.String, "Active team name (list_lookups kind=team); unknown names are rejected with closest matches") { Max = 100 },
        new("agent_id", FieldKind.Integer, "Agent id to assign"),
        new("ticket_type_id", FieldKind.Integer, "Ticket type id (list_lookups kind=ticket_type)"),
        new("outcome_id", FieldKind.Integer, "Outcome for the action that applies the proposal (list_lookups kind=outcome); needed to change status"),
        new("new_status_id", FieldKind.Integer, "Status to move the ticket to, applied with outcome_id (list_lookups kind=status)")
    ];

    internal static readonly IReadOnlyList<WorkflowToolSpec> All = [
        new("get_ticket", "Read the ticket this run is about, as HaloPSA has it now.", []),
        new("list_actions", "List the ticket's actions (notes, emails, status changes), newest first.", [
            new FieldSpec("count", FieldKind.Integer, "How many actions to return (1-50, default 20)") { Max = 50 }
        ]),
        new("list_lookups", "List HaloPSA values for ticket fields: status, ticket_type, outcome, category, priority, team, impact or urgency.", [
            new FieldSpec("kind", FieldKind.String, "Which list") { Required = true, Values = LookupKinds },
            new FieldSpec("list", FieldKind.Integer, "category only: which category list, 1-4, the same number as category_N (default 1)") { Max = 4 },
            new FieldSpec("ticket_type_id", FieldKind.Integer, "status, outcome: only those for this ticket type"),
            new FieldSpec("sla_id", FieldKind.Integer, "priority: only this SLA's priorities")
        ]),
        new("get_ticket_type", "Get a ticket type with its form fields.", [
            new FieldSpec("ticket_type_id", FieldKind.Integer, "Ticket type id") { Required = true }
        ]),
        new("get_outcome", "Get an outcome: its default status and the action fields it shows.", [
            new FieldSpec("outcome_id", FieldKind.Integer, "Outcome id") { Required = true }
        ]),
        new("get_client", "Read the ticket's client (customer).", []),
        new("get_user", "Read the ticket's end user.", []),
        new("get_asset", "Read an asset by id.", [
            new FieldSpec("asset_id", FieldKind.Integer, "Asset id") { Required = true }
        ]),
        new(ListRelatedTickets,
            "List other HaloPSA tickets for the triggering ticket's client or end user (never another client), to spot duplicates, " +
            "ongoing outages or recurring issues. Long details are excerpted.", [
            new FieldSpec("scope", FieldKind.String, "Match by 'client' (default) or 'user'") { Values = RelatedScopes },
            new FieldSpec("open_only", FieldKind.Boolean, "Only return open tickets (default false)"),
            new FieldSpec("search", FieldKind.String, "Optional keyword filter") { Max = 100 },
            new FieldSpec("limit", FieldKind.Integer, "Max tickets to return (1-25, default 10)") { Max = 25 }
        ]),
        new(SearchKb,
            "Search HaloPSA knowledge base articles for runbooks and known fixes. Article bodies are excerpted; use get_kb_article for the full text.", [
            new FieldSpec("search", FieldKind.String, "Search query") { Required = true, Max = 100 },
            new FieldSpec("limit", FieldKind.Integer, "Max articles to return (1-20, default 10)") { Max = 20 }
        ]),
        new(GetKbArticle, "Read one HaloPSA knowledge base article in full by id.", [
            new FieldSpec("id", FieldKind.Integer, "KB article id") { Required = true }
        ]),
        new(Propose,
            "Propose changes to this ticket for a human agent to review. Nothing is applied until an agent approves it. " +
            "Call at most once. draft_reply is stored as a draft for the agent and is never sent to anyone.", [
            new FieldSpec("reasoning", FieldKind.String, "Short reasoning for the reviewer (up to 1000 characters)") { Required = true, Max = 1_000 },
            new FieldSpec("changes", FieldKind.Object, "Ticket field changes; include only fields that should change") { Children = ChangeFields },
            new FieldSpec("private_note", FieldKind.String, "Private note to add to the ticket when the proposal is applied") { Max = MaxNoteChars },
            new FieldSpec("draft_reply", FieldKind.String, "Draft reply for the agent to review and send themselves; never sent") { Max = MaxNoteChars }
        ])
    ];

    internal static IReadOnlyList<WorkflowToolSpec> For(IEnumerable<string> allowed) {
        var names = allowed.ToHashSet(StringComparer.Ordinal);
        return [.. All.Where(t => names.Contains(t.Name))];
    }

    internal static async Task<string> ReadAsync(
        string tool, JsonObject input, WorkflowRunContext context, WorkflowHalo halo, CancellationToken cancellationToken) {
        var ticketId = context.TicketId;
        return tool switch {
            "get_ticket" => Render(Ticket(context.Ticket)),
            "list_actions" => Render(await ListActionsAsync(halo, ticketId, Int(input, "count") ?? 20, cancellationToken).ConfigureAwait(false)),
            "list_lookups" => Cap(await halo.RunReferenceAsync(c => HaloPsaMcpTools.RenderLookupsAsync(c, Text(input, "kind"), Int(input, "list"),
                Int(input, "sla_id"), Int(input, "ticket_type_id"), null, cancellationToken), cancellationToken).ConfigureAwait(false)),
            "get_ticket_type" => Cap(await halo.RunReferenceAsync(c => HaloPsaMcpTools.RenderTicketTypeAsync(c, Int(input, "ticket_type_id")!.Value,
                cancellationToken), cancellationToken).ConfigureAwait(false)),
            "get_outcome" => Cap(await halo.RunReferenceAsync(c => HaloPsaMcpTools.RenderOutcomeAsync(c, Int(input, "outcome_id")!.Value,
                cancellationToken), cancellationToken).ConfigureAwait(false)),
            "get_client" => HaloPsaJson.Int(context.Ticket, "client_id") is > 0 and var clientId
                ? Render(await halo.GetAsync($"/api/Client/{clientId}", null, cancellationToken).ConfigureAwait(false))
                : throw new ToolInputException("the ticket has no client"),
            "get_user" => HaloPsaJson.Int(context.Ticket, "user_id") is > 0 and var userId
                ? Render(await halo.GetAsync($"/api/Users/{userId}", new Dictionary<string, string> { ["includedetails"] = "true" },
                    cancellationToken).ConfigureAwait(false), HaloPsaMcpTools.UserDetailFields)
                : throw new ToolInputException("the ticket has no end user"),
            "get_asset" => Render(await halo.GetAsync(
                $"/api/Asset/{Int(input, "asset_id")!.Value.ToString(CultureInfo.InvariantCulture)}", null, cancellationToken).ConfigureAwait(false)),
            ListRelatedTickets => await ListRelatedTicketsAsync(halo, context, input, cancellationToken).ConfigureAwait(false),
            SearchKb => await SearchKbAsync(halo, Text(input, "search")!, Int(input, "limit") ?? 10, cancellationToken).ConfigureAwait(false),
            GetKbArticle => Render(await halo.GetAsync(
                $"/api/KBArticle/{Int(input, "id")!.Value.ToString(CultureInfo.InvariantCulture)}", null, cancellationToken).ConfigureAwait(false)),
            _ => throw new ToolInputException($"unknown tool {tool}")
        };
    }

    internal static JsonElement Ticket(JsonElement ticket) => HaloPsaMcpTools.TrimFields(ticket, HaloPsaMcpConstants.TicketDetailFields);

    internal static string Render(JsonElement data, string[]? fields = null) {
        var node = JsonSerializer.SerializeToNode(fields is null ? data : HaloPsaMcpTools.TrimFields(data, fields));
        ApiRedactor.Redact(node);
        return ApiOutputLimiter.Render(new JsonObject { ["data"] = node }, "data", MaxOutputChars);
    }

    private static async Task<JsonElement> ListActionsAsync(WorkflowHalo halo, int ticketId, int count, CancellationToken cancellationToken) {
        var data = await halo.GetAsync("/api/Actions", new Dictionary<string, string> {
            ["ticket_id"] = ticketId.ToString(CultureInfo.InvariantCulture),
            ["count"] = count.ToString(CultureInfo.InvariantCulture)
        }, cancellationToken).ConfigureAwait(false);
        return HaloPsaMcpTools.TrimFields(HaloPsaMcpTools.UnwrapCollectionPayload(data, "actions"), HaloPsaMcpConstants.ActionSummaryFields);
    }

    private static async Task<string> ListRelatedTicketsAsync(
        WorkflowHalo halo, WorkflowRunContext context, JsonObject input, CancellationToken cancellationToken) {
        var scope = Text(input, "scope") ?? "client";
        var filterField = scope == "user" ? "user_id" : "client_id";
        if (HaloPsaJson.Int(context.Ticket, filterField) is not (> 0 and var filterId)) {
            throw new ToolInputException($"the ticket has no {(scope == "user" ? "end user" : "client")}");
        }
        var limit = Int(input, "limit") ?? 10;
        var query = new Dictionary<string, string> {
            [filterField] = filterId.ToString(CultureInfo.InvariantCulture),
            ["pageinate"] = "true",
            ["page_no"] = "1",
            ["page_size"] = Math.Min(limit + 1, 26).ToString(CultureInfo.InvariantCulture)
        };
        if (Bool(input, "open_only") == true) {
            query["open_only"] = "true";
        }
        if (Text(input, "search") is { } search) {
            query["search"] = search;
        }
        var data = await halo.GetAsync("/api/Tickets", query, cancellationToken).ConfigureAwait(false);
        var rows = HaloPsaJson.Rows(data)
            .Where(r => HaloPsaJson.Int(r, "id") != context.TicketId)
            .Where(r => HaloPsaJson.Int(r, filterField) == filterId)
            .Take(limit)
            .Select(r => JsonSerializer.SerializeToNode(HaloPsaMcpTools.TrimFields(r, HaloPsaMcpConstants.TicketSummaryFields)))
            .ToList();
        var array = new JsonArray([.. rows]);
        ListExcerpt.TicketDetails.Apply(array);
        ApiRedactor.Redact(array);
        return ApiOutputLimiter.Render(new JsonObject {
            ["scope"] = scope,
            ["count"] = array.Count,
            ["tickets"] = array
        }, "tickets", MaxOutputChars);
    }

    private static async Task<string> SearchKbAsync(WorkflowHalo halo, string search, int limit, CancellationToken cancellationToken) {
        var data = await halo.GetAsync("/api/KBArticle", new Dictionary<string, string> {
            ["search"] = search,
            ["pageinate"] = "true",
            ["page_no"] = "1",
            ["page_size"] = limit.ToString(CultureInfo.InvariantCulture)
        }, cancellationToken).ConfigureAwait(false);
        var array = new JsonArray([.. HaloPsaJson.Rows(data).Take(limit).Select(r => JsonSerializer.SerializeToNode(r))]);
        ListExcerpt.KbArticleBodies.Apply(array);
        ApiRedactor.Redact(array);
        return ApiOutputLimiter.Render(new JsonObject {
            ["count"] = array.Count,
            ["articles"] = array
        }, "articles", MaxOutputChars);
    }

    private static string Cap(string text) => text.Length <= MaxOutputChars ? text : text[..MaxOutputChars] + "… [cut]";

    internal static int? Int(JsonObject input, string name) => input[name] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    internal static bool? Bool(JsonObject input, string name) => input[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    internal static string? Text(JsonObject input, string name) => input[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
