using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.Workflow;

internal sealed record WorkflowConditions {
    public IReadOnlySet<int>? TicketTypeIds { get; init; }
    public IReadOnlySet<string>? Teams { get; init; }
    public IReadOnlySet<int>? ClientIds { get; init; }
    public IReadOnlySet<int>? StatusIds { get; init; }

    /// <summary>Evaluated against a fresh read of the ticket, never against the webhook delivery.</summary>
    public bool Matches(JsonElement ticket) =>
        new[] {
            In(TicketTypeIds, HaloPsaJson.Int(ticket, "tickettype_id")),
            In(ClientIds, HaloPsaJson.Int(ticket, "client_id")),
            In(StatusIds, HaloPsaJson.Int(ticket, "status_id")),
            TeamMatches(HaloPsaJson.String(ticket, "team"))
        }.All(match => match);

    private bool TeamMatches(string? team) => Teams is null || (team is not null && Teams.Contains(team.Trim()));

    private static bool In(IReadOnlySet<int>? allowed, int? value) => allowed is null || (value is { } v && allowed.Contains(v));
}

internal sealed record WorkflowRule {
    public required string Name { get; init; }
    public bool Enabled { get; init; } = true;
    public required IReadOnlySet<int> Events { get; init; }
    public WorkflowConditions Conditions { get; init; } = new();
    public required string Prompt { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public required IReadOnlyList<string> AllowedTools { get; init; }
    public int? MaxTokens { get; init; }
    public int? TimeoutSeconds { get; init; }
}

internal static partial class WorkflowRules {
    internal const int MaxRules = 50;
    internal const int MaxPromptChars = 8_000;

    // Ticket events from the subscribed set; conditions and proposals need a ticket that still exists, so not "Ticket Deleted".
    internal static readonly int[] TicketEvents = [3, 19, 39, 76, 1032];

    private static readonly string[] RuleFields =
        ["name", "enabled", "events", "conditions", "prompt", "model", "effort", "allowed_tools", "max_tokens", "timeout_seconds"];

    private static readonly string[] ConditionFields = ["ticket_type_ids", "teams", "client_ids", "status_ids"];

    private static readonly Dictionary<string, int> EventsByName = CacheWebhookSetup.Events
        .Where(e => TicketEvents.Contains(e.Number))
        .ToDictionary(e => Normalize(e.Name), e => e.Number, StringComparer.Ordinal);

    internal static (List<WorkflowRule> Rules, List<string> Errors) Parse(string json) {
        var errors = new List<string>();
        var rules = new List<WorkflowRule>();
        JsonDocument doc;
        try {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        } catch (JsonException ex) {
            errors.Add($"not valid JSON (line {ex.LineNumber + 1})");
            return (rules, errors);
        }
        using (doc) {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("rules", out var list) || list.ValueKind != JsonValueKind.Array) {
                errors.Add("the file must be an object with a \"rules\" array");
                return (rules, errors);
            }
            errors.AddRange(root.EnumerateObject().Where(p => p.Name != "rules").Select(p => $"unknown top-level field '{p.Name}'"));
            if (list.GetArrayLength() == 0) {
                errors.Add("\"rules\" is empty");
            }
            if (list.GetArrayLength() > MaxRules) {
                errors.Add($"at most {MaxRules} rules are allowed");
            }
            var index = 0;
            foreach (var item in list.EnumerateArray()) {
                index++;
                if (ParseRule(item, $"rule {index}", errors) is { } rule) {
                    rules.Add(rule);
                }
            }
            errors.AddRange(rules.GroupBy(r => r.Name, StringComparer.Ordinal).Where(g => g.Count() > 1)
                .Select(g => $"rule name '{g.Key}' is used more than once"));
        }
        return (rules, errors);
    }

    private static WorkflowRule? ParseRule(JsonElement item, string where, List<string> errors) {
        if (item.ValueKind != JsonValueKind.Object) {
            errors.Add($"{where}: must be an object");
            return null;
        }
        var before = errors.Count;
        var name = Text(item, "name", where, errors, required: true);
        if (name is not null) {
            if (!NamePattern().IsMatch(name)) {
                errors.Add($"{where}: name '{name}' must be 1-64 characters of a-z, 0-9, - or _, starting with a letter or digit");
            }
            where = $"rule '{name}'";
        }
        errors.AddRange(item.EnumerateObject().Where(p => !RuleFields.Contains(p.Name, StringComparer.Ordinal))
            .Select(p => $"{where}: unknown field '{p.Name}'"));

        var enabled = true;
        if (item.TryGetProperty("enabled", out var en)) {
            if (en.ValueKind is JsonValueKind.True or JsonValueKind.False) {
                enabled = en.GetBoolean();
            } else {
                errors.Add($"{where}: enabled must be true or false");
            }
        }
        var events = Events(item, where, errors);
        var conditions = Conditions(item, where, errors);
        var prompt = Text(item, "prompt", where, errors, required: true);
        if (prompt is { Length: > MaxPromptChars }) {
            errors.Add($"{where}: prompt is longer than {MaxPromptChars} characters");
        }
        var model = Text(item, "model", where, errors, required: false);
        if (model is not null && !WorkflowOptions.IsModelName(model)) {
            errors.Add($"{where}: model '{model}' isn't a model id such as {WorkflowOptions.DefaultModel}");
        }
        var effort = Text(item, "effort", where, errors, required: false)?.ToLowerInvariant();
        if (effort is not null && !WorkflowOptions.Efforts.Contains(effort, StringComparer.Ordinal)) {
            errors.Add($"{where}: effort must be one of {string.Join(", ", WorkflowOptions.Efforts)}");
        }
        var tools = AllowedTools(item, where, errors);
        var maxTokens = Int(item, "max_tokens", where, 10_000, 2_000_000, errors);
        var timeout = Int(item, "timeout_seconds", where, 10, 900, errors);

        return errors.Count > before ? null : new WorkflowRule {
            Name = name!,
            Enabled = enabled,
            Events = events,
            Conditions = conditions,
            Prompt = prompt!.Trim(),
            Model = model,
            Effort = effort,
            AllowedTools = tools,
            MaxTokens = maxTokens,
            TimeoutSeconds = timeout
        };
    }

    private static HashSet<int> Events(JsonElement item, string where, List<string> errors) {
        var result = new HashSet<int>();
        if (!item.TryGetProperty("events", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) {
            errors.Add($"{where}: events must be a non-empty array of ticket event names or numbers");
            return result;
        }
        foreach (var value in list.EnumerateArray()) {
            int? number = value.ValueKind switch {
                JsonValueKind.Number when value.TryGetInt32(out var n) && TicketEvents.Contains(n) => n,
                JsonValueKind.String when EventsByName.TryGetValue(Normalize(value.GetString() ?? ""), out var byName) => byName,
                JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && TicketEvents.Contains(s) => s,
                _ => null
            };
            if (number is { } known) {
                result.Add(known);
            } else {
                errors.Add($"{where}: event {value.GetRawText()} isn't a ticket event the webhook subscribes to; use one of " +
                           string.Join(", ", CacheWebhookSetup.Events.Where(e => TicketEvents.Contains(e.Number)).Select(e => $"\"{e.Name}\" ({e.Number})")));
            }
        }
        return result;
    }

    private static WorkflowConditions Conditions(JsonElement item, string where, List<string> errors) {
        if (!item.TryGetProperty("conditions", out var c)) {
            return new WorkflowConditions();
        }
        if (c.ValueKind != JsonValueKind.Object) {
            errors.Add($"{where}: conditions must be an object");
            return new WorkflowConditions();
        }
        errors.AddRange(c.EnumerateObject().Where(p => !ConditionFields.Contains(p.Name, StringComparer.Ordinal))
            .Select(p => $"{where}: unknown condition '{p.Name}'; conditions are {string.Join(", ", ConditionFields)}"));
        return new WorkflowConditions {
            TicketTypeIds = IdSet(c, "ticket_type_ids", where, errors),
            ClientIds = IdSet(c, "client_ids", where, errors),
            StatusIds = IdSet(c, "status_ids", where, errors),
            Teams = TextSet(c, "teams", where, errors)
        };
    }

    private static HashSet<int>? IdSet(JsonElement c, string field, string where, List<string> errors) {
        if (!c.TryGetProperty(field, out var list)) {
            return null;
        }
        var values = list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        if (values.Count == 0 || !values.TrueForAll(v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0)) {
            errors.Add($"{where}: conditions.{field} must be a non-empty array of positive ids");
            return null;
        }
        return values.Select(v => v.GetInt32()).ToHashSet();
    }

    private static HashSet<string>? TextSet(JsonElement c, string field, string where, List<string> errors) {
        if (!c.TryGetProperty(field, out var list)) {
            return null;
        }
        var values = list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        if (values.Count == 0 || !values.TrueForAll(v => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))) {
            errors.Add($"{where}: conditions.{field} must be a non-empty array of names");
            return null;
        }
        return values.Select(v => v.GetString()!.Trim()).ToHashSet(StringComparer.Ordinal);
    }

    private static List<string> AllowedTools(JsonElement item, string where, List<string> errors) {
        if (!item.TryGetProperty("allowed_tools", out var list) || list.ValueKind != JsonValueKind.Array) {
            errors.Add($"{where}: allowed_tools must be an array that includes {WorkflowTools.Propose}");
            return [];
        }
        var names = list.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText()).ToList();
        errors.AddRange(names.Where(n => !WorkflowTools.All.Any(t => t.Name == n))
            .Select(n => $"{where}: '{n}' isn't a workflow tool; tools are {string.Join(", ", WorkflowTools.All.Select(t => t.Name))}"));
        if (!names.Contains(WorkflowTools.Propose, StringComparer.Ordinal)) {
            errors.Add($"{where}: allowed_tools must include {WorkflowTools.Propose}, the only way a run produces anything");
        }
        return names.Distinct(StringComparer.Ordinal).ToList();
    }

    private static string? Text(JsonElement item, string field, string where, List<string> errors, bool required) {
        if (!item.TryGetProperty(field, out var value)) {
            if (required) {
                errors.Add($"{where}: {field} is required");
            }
            return null;
        }
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())) {
            errors.Add($"{where}: {field} must be a non-empty string");
            return null;
        }
        return value.GetString()!.Trim();
    }

    private static int? Int(JsonElement item, string field, string where, int min, int max, List<string> errors) {
        if (!item.TryGetProperty(field, out var value)) {
            return null;
        }
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && Math.Clamp(n, min, max) == n) {
            return n;
        }
        errors.Add($"{where}: {field} must be an integer from {min} to {max}");
        return null;
    }

    private static string Normalize(string name) => new([.. name.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit)]);

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
