using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Workflow;

namespace HaloPsaMcp.Modules.Triggers;

/// <summary>Ticket-level include and exclude filter conditions evaluated against a HaloPSA ticket.</summary>
internal sealed record TriggerConditions {
    public IReadOnlySet<int>? TicketTypeIds { get; init; }
    public IReadOnlySet<string>? Teams { get; init; }
    public IReadOnlySet<int>? ClientIds { get; init; }
    public IReadOnlySet<int>? StatusIds { get; init; }
    public IReadOnlySet<int>? PriorityIds { get; init; }
    public IReadOnlySet<string>? Categories { get; init; }
    public IReadOnlyList<string>? SummaryContains { get; init; }
    public IReadOnlySet<int>? ExcludeTicketTypeIds { get; init; }
    public IReadOnlySet<string>? ExcludeTeams { get; init; }
    public IReadOnlySet<int>? ExcludeClientIds { get; init; }
    public IReadOnlySet<int>? ExcludeStatusIds { get; init; }
    public IReadOnlySet<int>? ExcludePriorityIds { get; init; }
    public IReadOnlySet<string>? ExcludeCategories { get; init; }
    public IReadOnlyList<string>? ExcludeSummaryContains { get; init; }

    internal bool HasAny =>
        TicketTypeIds is not null ||
        Teams is not null ||
        ClientIds is not null ||
        StatusIds is not null ||
        PriorityIds is not null ||
        Categories is not null ||
        SummaryContains is not null ||
        ExcludeTicketTypeIds is not null ||
        ExcludeTeams is not null ||
        ExcludeClientIds is not null ||
        ExcludeStatusIds is not null ||
        ExcludePriorityIds is not null ||
        ExcludeCategories is not null ||
        ExcludeSummaryContains is not null;

    internal bool Matches(JsonElement ticket) => DescribeMismatch(ticket) is null;

    internal string? DescribeMismatch(JsonElement ticket) {
        var ticketTypeId = HaloPsaJson.Int(ticket, "tickettype_id");
        if (!In(TicketTypeIds, ticketTypeId)) {
            return "ticket_type_id does not match ticket_type_ids";
        }
        if (Excluded(ExcludeTicketTypeIds, ticketTypeId)) {
            return "excluded by exclude_ticket_type_ids";
        }

        var clientId = HaloPsaJson.Int(ticket, "client_id");
        if (!In(ClientIds, clientId)) {
            return "client_id does not match client_ids";
        }
        if (Excluded(ExcludeClientIds, clientId)) {
            return "excluded by exclude_client_ids";
        }

        var statusId = HaloPsaJson.Int(ticket, "status_id");
        if (!In(StatusIds, statusId)) {
            return "status_id does not match status_ids";
        }
        if (Excluded(ExcludeStatusIds, statusId)) {
            return "excluded by exclude_status_ids";
        }

        var priorityId = HaloPsaJson.Int(ticket, "priority_id");
        if (!In(PriorityIds, priorityId)) {
            return "priority_id does not match priority_ids";
        }
        if (Excluded(ExcludePriorityIds, priorityId)) {
            return "excluded by exclude_priority_ids";
        }

        var team = HaloPsaJson.String(ticket, "team");
        if (!TeamMatches(team)) {
            return "team does not match teams";
        }
        if (TeamExcluded(team)) {
            return "excluded by exclude_teams";
        }

        if (!CategoryMatches(ticket)) {
            return "category does not match categories";
        }
        if (CategoryExcluded(ticket)) {
            return "excluded by exclude_categories";
        }

        var summary = HaloPsaJson.String(ticket, "summary");
        if (!SummaryMatches(summary)) {
            return "summary does not match summary_contains";
        }
        if (SummaryExcluded(summary)) {
            return "excluded by exclude_summary_contains";
        }

        return null;
    }

    private bool TeamMatches(string? team) =>
        Teams is null || (team is not null && Teams.Contains(team.Trim()));

    private bool TeamExcluded(string? team) =>
        ExcludeTeams is not null && !string.IsNullOrWhiteSpace(team) && ExcludeTeams.Contains(team.Trim());

    private bool CategoryMatches(JsonElement ticket) {
        if (Categories is null) {
            return true;
        }
        return TicketCategories(ticket).Any(c => Categories.Contains(c));
    }

    private bool CategoryExcluded(JsonElement ticket) =>
        ExcludeCategories is not null && TicketCategories(ticket).Any(c => ExcludeCategories.Contains(c));

    private static IEnumerable<string> TicketCategories(JsonElement ticket) {
        string?[] fields = [
            HaloPsaJson.String(ticket, "category_1"),
            HaloPsaJson.String(ticket, "category_2"),
            HaloPsaJson.String(ticket, "category_3"),
            HaloPsaJson.String(ticket, "category_4")
        ];
        foreach (var c in fields) {
            if (!string.IsNullOrWhiteSpace(c)) {
                yield return c.Trim();
            }
        }
    }

    private bool SummaryMatches(string? summary) =>
        SummaryContains is null ||
        (!string.IsNullOrEmpty(summary) && SummaryContains.Any(needle => summary.Contains(needle, StringComparison.OrdinalIgnoreCase)));

    private bool SummaryExcluded(string? summary) =>
        ExcludeSummaryContains is not null &&
        !string.IsNullOrEmpty(summary) &&
        ExcludeSummaryContains.Any(needle => summary.Contains(needle, StringComparison.OrdinalIgnoreCase));

    private static bool In(IReadOnlySet<int>? allowed, int? value) =>
        allowed is null || (value is { } v && allowed.Contains(v));

    private static bool Excluded(IReadOnlySet<int>? blocked, int? value) =>
        blocked is not null && value is { } v && blocked.Contains(v);
}

internal enum TriggerKind {
    Event,
    Schedule,
    OnDemand
}

internal sealed record TriggerDefinition {
    public required string Name { get; init; }
    public bool Enabled { get; init; } = true;
    public string? Description { get; init; }
    public required TriggerKind Kind { get; init; }
    public IReadOnlySet<int>? Events { get; init; }
    public IReadOnlySet<string>? RecordTypes { get; init; }
    public TriggerConditions Conditions { get; init; } = new();
    public string? Schedule { get; init; }
    public CronSchedule? ParsedSchedule { get; init; }
    public string? TimezoneId { get; init; }
    public TimeZoneInfo ResolvedTimeZone { get; init; } = TimeZoneInfo.Utc;
    public required Uri TargetUrl { get; init; }
    public string? SigningSecretEnv { get; init; }
    public string? AuthHeaderEnv { get; init; }
    public string? Skill { get; init; }
    public JsonObject? Metadata { get; init; }
}

/// <summary>Configuration for the open event and cron trigger router (<c>HALOPSA_TRIGGERS_FILE</c>).</summary>
internal sealed partial record TriggerOptions {
    internal const string FileEnv = "HALOPSA_TRIGGERS_FILE";
    internal const string TimeoutSecondsEnv = "HALOPSA_TRIGGERS_TIMEOUT_SECONDS";
    internal const string MaxRetriesEnv = "HALOPSA_TRIGGERS_MAX_RETRIES";

    internal const int MaxTriggers = 100;
    internal const int MaxDescriptionChars = 300;
    internal const int MaxSkillChars = 200;

    internal static readonly TriggerOptions Disabled = new();

    private static readonly string[] TriggerFields = [
        "name", "enabled", "description", "events", "record_types", "conditions",
        "schedule", "timezone", "on_demand", "target_url", "signing_secret_env", "auth_header_env",
        "skill", "metadata"
    ];

    private static readonly string[] ConditionFields = [
        "ticket_type_ids", "teams", "client_ids", "status_ids", "priority_ids", "categories", "summary_contains",
        "exclude_ticket_type_ids", "exclude_teams", "exclude_client_ids", "exclude_status_ids",
        "exclude_priority_ids", "exclude_categories", "exclude_summary_contains"
    ];

    private static readonly Dictionary<string, int> EventsByName = CacheWebhookSetup.Events
        .ToDictionary(e => NormalizeEventName(e.Name), e => e.Number, StringComparer.Ordinal);

    private static readonly HashSet<int> KnownEventNumbers = [.. CacheWebhookSetup.Events.Select(e => e.Number)];

    private static readonly HashSet<string> AllowedRecordTypes = new(
        EventInboxDeliveries.RecordTypes.Where(r => r != "unknown"), StringComparer.Ordinal);

    public bool Enabled { get; init; }
    public IReadOnlyList<TriggerDefinition> Triggers { get; init; } = [];
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxRetries { get; init; } = 3;
    public string? HaloClientId { get; init; }
    public string? HaloClientSecret { get; init; }

    internal bool HasEnabledSchedules => Enabled && Triggers.Any(t => t.Enabled && t.Kind == TriggerKind.Schedule);
    internal bool HasEnabledEvents => Enabled && Triggers.Any(t => t.Enabled && t.Kind == TriggerKind.Event);

    internal static bool IsConfigured =>
        McpRuntime.HostMode == McpHostMode.Http && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(FileEnv));

    internal static TriggerOptions FromConfiguration(IConfiguration configuration, McpHostMode? hostMode = null) {
        ArgumentNullException.ThrowIfNull(configuration);
        var mode = hostMode ?? McpRuntime.HostMode;
        var path = configuration[FileEnv];
        if (mode != McpHostMode.Http || string.IsNullOrWhiteSpace(path)) {
            return Disabled;
        }

        var problems = new List<string>();
        var timeoutSeconds = ReadInt(configuration, TimeoutSecondsEnv, 15, 1, 120, problems);
        var maxRetries = ReadInt(configuration, MaxRetriesEnv, 3, 0, 5, problems);

        string json;
        try {
            json = File.ReadAllText(path.Trim());
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            throw new InvalidOperationException(
                $"The trigger router is configured ({FileEnv}) but '{path.Trim()}' cannot be read ({ex.GetType().Name}).");
        }

        var (triggers, parseErrors) = Parse(json, validateSecrets: true);
        problems.AddRange(parseErrors.Select(e => $"{FileEnv}: {e}"));

        var haloClientId = ReadValue(configuration[ClientCredentialsOptions.HaloClientIdEnv])
            ?? ReadValue(configuration[WorkflowOptions.ClientIdEnv]);
        var haloClientSecret = ReadSecret(configuration, ClientCredentialsOptions.HaloClientSecretEnv)
            ?? ReadSecret(configuration, WorkflowOptions.ClientSecretEnv);

        if (triggers.Any(t => t.Enabled && t.Conditions.HasAny) &&
            (string.IsNullOrEmpty(haloClientId) || string.IsNullOrEmpty(haloClientSecret))) {
            problems.Add(
                $"Triggers with ticket conditions require HaloPSA service credentials ({ClientCredentialsOptions.HaloClientIdEnv}/{ClientCredentialsOptions.HaloClientSecretEnv} or {WorkflowOptions.ClientIdEnv}/{WorkflowOptions.ClientSecretEnv}) to fetch fresh ticket data.");
        }

        if (problems.Count > 0) {
            throw new InvalidOperationException(
                $"The trigger router ({FileEnv}) configuration is invalid:\n- " + string.Join("\n- ", problems));
        }

        return new TriggerOptions {
            Enabled = true,
            Triggers = triggers,
            RequestTimeout = TimeSpan.FromSeconds(timeoutSeconds),
            MaxRetries = maxRetries,
            HaloClientId = haloClientId,
            HaloClientSecret = haloClientSecret
        };
    }

    internal static (List<TriggerDefinition> Triggers, List<string> Errors) Parse(string json, bool validateSecrets = false) {
        var errors = new List<string>();
        var triggers = new List<TriggerDefinition>();
        JsonDocument doc;
        try {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        } catch (JsonException ex) {
            errors.Add($"not valid JSON (line {ex.LineNumber + 1})");
            return (triggers, errors);
        }

        using (doc) {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("triggers", out var list) ||
                list.ValueKind != JsonValueKind.Array) {
                errors.Add("the file must be an object with a \"triggers\" array");
                return (triggers, errors);
            }

            errors.AddRange(root.EnumerateObject()
                .Where(p => p.Name != "triggers")
                .Select(p => $"unknown top-level field '{p.Name}'"));

            if (list.GetArrayLength() == 0) {
                errors.Add("\"triggers\" is empty");
            }
            if (list.GetArrayLength() > MaxTriggers) {
                errors.Add($"at most {MaxTriggers} triggers are allowed");
            }

            var index = 0;
            foreach (var item in list.EnumerateArray()) {
                index++;
                if (ParseTrigger(item, $"trigger {index}", validateSecrets, errors) is { } trigger) {
                    triggers.Add(trigger);
                }
            }

            errors.AddRange(triggers
                .GroupBy(t => t.Name, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => $"trigger name '{g.Key}' is used more than once"));
        }

        return (triggers, errors);
    }

    private static TriggerDefinition? ParseTrigger(JsonElement item, string where, bool validateSecrets, List<string> errors) {
        if (item.ValueKind != JsonValueKind.Object) {
            errors.Add($"{where}: must be an object");
            return null;
        }
        var before = errors.Count;
        var name = ReadText(item, "name", where, errors, required: true);
        if (name is not null) {
            if (!NamePattern().IsMatch(name)) {
                errors.Add($"{where}: name '{name}' must be 1-64 characters of a-z, 0-9, - or _, starting with a letter or digit");
            }
            where = $"trigger '{name}'";
        }

        errors.AddRange(item.EnumerateObject()
            .Where(p => !TriggerFields.Contains(p.Name, StringComparer.Ordinal))
            .Select(p => $"{where}: unknown field '{p.Name}'"));

        var enabled = true;
        if (item.TryGetProperty("enabled", out var en)) {
            if (en.ValueKind is JsonValueKind.True or JsonValueKind.False) {
                enabled = en.GetBoolean();
            } else {
                errors.Add($"{where}: enabled must be true or false");
            }
        }

        var description = ReadText(item, "description", where, errors, required: false);
        if (description is { Length: > MaxDescriptionChars }) {
            errors.Add($"{where}: description is longer than {MaxDescriptionChars} characters");
        }

        var hasEvents = item.TryGetProperty("events", out _);
        var hasRecordTypes = item.TryGetProperty("record_types", out _);
        var hasSchedule = item.TryGetProperty("schedule", out _);
        var onDemand = false;
        if (item.TryGetProperty("on_demand", out var od)) {
            if (od.ValueKind is JsonValueKind.True or JsonValueKind.False) {
                onDemand = od.GetBoolean();
            } else {
                errors.Add($"{where}: on_demand must be true or false");
            }
        }
        var isEvent = hasEvents || hasRecordTypes;
        var modeCount = (isEvent ? 1 : 0) + (hasSchedule ? 1 : 0) + (onDemand ? 1 : 0);

        if (modeCount > 1) {
            errors.Add($"{where}: specify only one of events/record_types, schedule, or on_demand: true (not both)");
        } else if (modeCount == 0) {
            errors.Add($"{where}: must specify events/record_types, a 5-field cron schedule, or on_demand: true");
        }

        HashSet<int>? events = hasEvents ? ParseEvents(item, where, errors) : null;
        HashSet<string>? recordTypes = hasRecordTypes ? ParseRecordTypes(item, where, errors) : null;
        var conditions = ParseConditions(item, where, errors);
        if ((hasSchedule || onDemand) && conditions.HasAny) {
            errors.Add($"{where}: ticket conditions are only supported on event triggers");
        }

        string? scheduleRaw = null;
        CronSchedule? parsedSchedule = null;
        string? timezoneId = null;
        var resolvedZone = OrgTimeZone.Configured ?? TimeZoneInfo.Utc;

        if (hasSchedule) {
            scheduleRaw = ReadText(item, "schedule", where, errors, required: true);
            if (scheduleRaw is not null && !CronSchedule.TryParse(scheduleRaw, out parsedSchedule, out var cronError)) {
                errors.Add($"{where}: {cronError}");
            }
            timezoneId = ReadText(item, "timezone", where, errors, required: false);
            if (timezoneId is not null) {
                if (TimeZoneInfo.TryFindSystemTimeZoneById(timezoneId, out var found)) {
                    resolvedZone = found;
                } else {
                    errors.Add($"{where}: timezone '{timezoneId}' is not a valid IANA time zone");
                }
            }
        } else if (item.TryGetProperty("timezone", out _)) {
            errors.Add($"{where}: timezone is only supported on scheduled triggers");
        }

        var targetUrl = ParseTargetUrl(item, where, errors);
        var signingSecretEnv = ParseEnvVarName(item, "signing_secret_env", where, enabled && validateSecrets, errors);
        var authHeaderEnv = ParseEnvVarName(item, "auth_header_env", where, enabled && validateSecrets, errors);

        var skill = ReadText(item, "skill", where, errors, required: false);
        if (skill is { Length: > MaxSkillChars }) {
            errors.Add($"{where}: skill is longer than {MaxSkillChars} characters");
        }

        JsonObject? metadata = null;
        if (item.TryGetProperty("metadata", out var metaEl)) {
            if (metaEl.ValueKind != JsonValueKind.Object) {
                errors.Add($"{where}: metadata must be a JSON object");
            } else {
                metadata = JsonNode.Parse(metaEl.GetRawText()) as JsonObject;
            }
        }

        if (errors.Count > before || targetUrl is null || name is null) {
            return null;
        }

        return new TriggerDefinition {
            Name = name,
            Enabled = enabled,
            Description = description,
            Kind = hasSchedule ? TriggerKind.Schedule : onDemand ? TriggerKind.OnDemand : TriggerKind.Event,
            Events = events,
            RecordTypes = recordTypes,
            Conditions = conditions,
            Schedule = scheduleRaw,
            ParsedSchedule = parsedSchedule,
            TimezoneId = timezoneId,
            ResolvedTimeZone = resolvedZone,
            TargetUrl = targetUrl,
            SigningSecretEnv = signingSecretEnv,
            AuthHeaderEnv = authHeaderEnv,
            Skill = skill,
            Metadata = metadata
        };
    }

    private static HashSet<int>? ParseEvents(JsonElement item, string where, List<string> errors) {
        if (!item.TryGetProperty("events", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) {
            errors.Add($"{where}: events must be a non-empty array of event names or numbers");
            return null;
        }
        var result = new HashSet<int>();
        foreach (var value in list.EnumerateArray()) {
            int? number = value.ValueKind switch {
                JsonValueKind.Number when value.TryGetInt32(out var n) && KnownEventNumbers.Contains(n) => n,
                JsonValueKind.String when EventsByName.TryGetValue(NormalizeEventName(value.GetString() ?? ""), out var byName) => byName,
                JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && KnownEventNumbers.Contains(s) => s,
                _ => null
            };
            if (number is { } known) {
                result.Add(known);
            } else {
                errors.Add($"{where}: event {value.GetRawText()} isn't a subscribed HaloPSA webhook event");
            }
        }
        return result;
    }

    private static HashSet<string>? ParseRecordTypes(JsonElement item, string where, List<string> errors) {
        if (!item.TryGetProperty("record_types", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0) {
            errors.Add($"{where}: record_types must be a non-empty array of record types ({string.Join(", ", AllowedRecordTypes)})");
            return null;
        }
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in list.EnumerateArray()) {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim().ToLowerInvariant() : null;
            if (text is not null && AllowedRecordTypes.Contains(text)) {
                result.Add(text);
            } else {
                errors.Add($"{where}: record_type {value.GetRawText()} isn't valid; use one of {string.Join(", ", AllowedRecordTypes)}");
            }
        }
        return result;
    }

    internal static TriggerConditions ParseConditions(JsonElement item, string where, List<string> errors) {
        if (!item.TryGetProperty("conditions", out var c)) {
            return new TriggerConditions();
        }
        if (c.ValueKind != JsonValueKind.Object) {
            errors.Add($"{where}: conditions must be an object");
            return new TriggerConditions();
        }
        errors.AddRange(c.EnumerateObject()
            .Where(p => !ConditionFields.Contains(p.Name, StringComparer.Ordinal))
            .Select(p => $"{where}: unknown condition '{p.Name}'; conditions are {string.Join(", ", ConditionFields)}"));
        return new TriggerConditions {
            TicketTypeIds = ParseIdSet(c, "ticket_type_ids", where, errors),
            ClientIds = ParseIdSet(c, "client_ids", where, errors),
            StatusIds = ParseIdSet(c, "status_ids", where, errors),
            PriorityIds = ParseIdSet(c, "priority_ids", where, errors),
            Teams = ParseTextSet(c, "teams", where, errors, StringComparer.OrdinalIgnoreCase),
            Categories = ParseTextSet(c, "categories", where, errors, StringComparer.OrdinalIgnoreCase),
            SummaryContains = ParseTextList(c, "summary_contains", where, errors),
            ExcludeTicketTypeIds = ParseIdSet(c, "exclude_ticket_type_ids", where, errors),
            ExcludeClientIds = ParseIdSet(c, "exclude_client_ids", where, errors),
            ExcludeStatusIds = ParseIdSet(c, "exclude_status_ids", where, errors),
            ExcludePriorityIds = ParseIdSet(c, "exclude_priority_ids", where, errors),
            ExcludeTeams = ParseTextSet(c, "exclude_teams", where, errors, StringComparer.OrdinalIgnoreCase),
            ExcludeCategories = ParseTextSet(c, "exclude_categories", where, errors, StringComparer.OrdinalIgnoreCase),
            ExcludeSummaryContains = ParseTextList(c, "exclude_summary_contains", where, errors)
        };
    }

    private static Uri? ParseTargetUrl(JsonElement item, string where, List<string> errors) {
        var raw = ReadText(item, "target_url", where, errors, required: true);
        if (raw is null) {
            return null;
        }
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
             !(string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) && uri.IsLoopback))) {
            errors.Add($"{where}: target_url must be an https URL (or http on localhost) without embedded credentials or fragment");
            return null;
        }
        return uri;
    }

    private static string? ParseEnvVarName(JsonElement item, string field, string where, bool requirePresent, List<string> errors) {
        var name = ReadText(item, field, where, errors, required: false);
        if (name is null) {
            return null;
        }
        if (!EnvVarPattern().IsMatch(name)) {
            errors.Add($"{where}: {field} '{name}' must be a valid environment variable name (A-Z, 0-9, _)");
            return null;
        }
        if (requirePresent && !SecretEnv.IsSet(name)) {
            errors.Add($"{where}: {field} references '{name}' which is not set (set {name} or {name}_FILE)");
        }
        return name;
    }

    private static HashSet<int>? ParseIdSet(JsonElement c, string field, string where, List<string> errors) {
        if (!c.TryGetProperty(field, out var list)) {
            return null;
        }
        var values = list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        if (values.Count == 0 || !values.TrueForAll(v => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n > 0)) {
            errors.Add($"{where}: conditions.{field} must be a non-empty array of positive integers");
            return null;
        }
        return [.. values.Select(v => v.GetInt32())];
    }

    private static HashSet<string>? ParseTextSet(JsonElement c, string field, string where, List<string> errors, StringComparer comparer) {
        var list = ParseTextList(c, field, where, errors);
        return list is null ? null : new HashSet<string>(list, comparer);
    }

    private static List<string>? ParseTextList(JsonElement c, string field, string where, List<string> errors) {
        if (!c.TryGetProperty(field, out var list)) {
            return null;
        }
        var values = list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        if (values.Count == 0 || !values.TrueForAll(v => v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))) {
            errors.Add($"{where}: conditions.{field} must be a non-empty array of non-empty strings");
            return null;
        }
        return [.. values.Select(v => v.GetString()!.Trim())];
    }

    private static string? ReadText(JsonElement item, string field, string where, List<string> errors, bool required) {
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

    private static int ReadInt(IConfiguration configuration, string name, int fallback, int min, int max, List<string> problems) {
        var raw = configuration[name];
        if (string.IsNullOrWhiteSpace(raw)) {
            return fallback;
        }
        if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max) {
            return value;
        }
        problems.Add($"{name} must be an integer from {min} to {max}");
        return fallback;
    }

    private static string? ReadValue(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ReadSecret(IConfiguration configuration, string name) =>
        ReadValue(SecretEnv.Get(name)) ?? ReadValue(configuration[name]);

    private static string NormalizeEventName(string name) =>
        new([.. name.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit)]);

    public override string ToString() => nameof(TriggerOptions);

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[A-Z_][A-Z0-9_]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex EnvVarPattern();
}
