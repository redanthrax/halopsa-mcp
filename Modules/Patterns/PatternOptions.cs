using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Triggers;
using HaloPsaMcp.Modules.Workflow;

namespace HaloPsaMcp.Modules.Patterns;

/// <summary>
/// Customizable pattern kind definition (e.g. <c>solution</c>, <c>dispatch</c>, <c>scheduling</c>,
/// <c>investigation</c>, or any MSP-defined kind). Controls which events trigger learning, which
/// events trigger matching, the match count threshold, action mode, scope, and AI prompts.
/// </summary>
internal sealed record PatternKindConfig {
    public required string Name { get; init; }
    public bool Enabled { get; init; } = true;
    public string Description { get; init; } = "";
    public required IReadOnlySet<int> LearnEvents { get; init; }
    public required IReadOnlySet<int> MatchEvents { get; init; }
    public int? MinCount { get; init; }
    public PatternActionMode DefaultAction { get; init; } = PatternActionMode.PrivateNote;
    public string? TriggerName { get; init; }
    public PatternScope Scope { get; init; } = PatternScope.Tenant;
    public required string ExtractPrompt { get; init; }
    public string? MatchPrompt { get; init; }
    public TriggerConditions Conditions { get; init; } = new();
}

/// <summary>Configuration for the PostgreSQL-backed Ticket Playbooks learning and matching engine.</summary>
internal sealed record PatternOptions {
    internal const string EnabledEnv = "HALOPSA_PLAYBOOKS_ENABLED";
    internal const string PostgresConnectionEnv = "HALOPSA_POSTGRES_CONNECTION";
    internal const string ConfigFileEnv = "HALOPSA_PLAYBOOKS_CONFIG_FILE";
    internal const string MinCountEnv = "HALOPSA_PLAYBOOKS_MIN_COUNT";
    internal const string NoteOutcomeEnv = "HALOPSA_PLAYBOOKS_NOTE_OUTCOME_ID";
    internal const string MaxRunsPerDayEnv = "HALOPSA_PLAYBOOKS_MAX_RUNS_PER_DAY";
    internal const string ConcurrencyEnv = "HALOPSA_PLAYBOOKS_CONCURRENCY";
    internal const string ModelEnv = "HALOPSA_PLAYBOOKS_MODEL";
    internal const string ClientIdEnv = "HALOPSA_PLAYBOOKS_CLIENT_ID";
    internal const string ClientSecretEnv = "HALOPSA_PLAYBOOKS_CLIENT_SECRET";
    internal const string AgentIdEnv = "HALOPSA_PLAYBOOKS_AGENT_ID";

    internal const int MaxKinds = 25;
    internal const int MaxPromptChars = 4_000;
    internal const int DefaultMinCount = 3;
    internal const int DefaultMatchEvent = 3; // New Ticket Logged

    internal static readonly PatternOptions Disabled = new();

    internal static PatternKindConfig BuildCustomMatchKind(string name) => new() {
        Name = name,
        Enabled = true,
        Description = $"Custom Ticket Playbook kind '{name}' created via MCP.",
        LearnEvents = new HashSet<int>(),
        MatchEvents = new HashSet<int> { DefaultMatchEvent },
        MinCount = null,
        DefaultAction = PatternActionMode.PrivateNote,
        Scope = PatternScope.Tenant,
        ExtractPrompt = DefaultSolutionKind.ExtractPrompt
    };

    internal static readonly PatternKindConfig DefaultSolutionKind = new() {
        Name = "solution",
        Enabled = true,
        Description = "Recurring ticket issues and their verified resolutions; posts a private likely-solution note once observed enough times.",
        LearnEvents = new HashSet<int> { 39 }, // Closed
        MatchEvents = new HashSet<int> { 3 },  // New Ticket Logged
        MinCount = null,
        DefaultAction = PatternActionMode.PrivateNote,
        Scope = PatternScope.Tenant,
        ExtractPrompt = "Identify the underlying repeatable technical issue and the concrete steps that resolved it. " +
                        "Strip all customer names, people names, email addresses, ticket IDs, hostnames, IPs, and secrets. " +
                        "Skip one-off requests, spam, or tickets with no clear resolution."
    };

    private static readonly string[] KindFields = [
        "name", "enabled", "description", "learn_events", "match_events", "min_count",
        "default_action", "trigger_name", "scope", "extract_prompt", "match_prompt", "conditions"
    ];

    private static readonly string[] ConditionFields = [
        "ticket_type_ids", "teams", "client_ids", "status_ids", "priority_ids", "categories", "summary_contains"
    ];

    private static readonly Dictionary<string, int> EventsByName = CacheWebhookSetup.Events
        .Where(e => WorkflowRules.TicketEvents.Contains(e.Number))
        .ToDictionary(e => NormalizeEventName(e.Name), e => e.Number, StringComparer.Ordinal);

    public bool Enabled { get; init; }
    public string PostgresConnection { get; init; } = "";
    public string Provider { get; init; } = WorkflowOptions.AnthropicProvider;
    public string ApiKey { get; init; } = "";
    public string? BaseUrl { get; init; }
    public string? ApiVersion { get; init; }
    public string Model { get; init; } = WorkflowOptions.DefaultModel;
    public string Effort { get; init; } = WorkflowOptions.NoEffort;
    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";
    public int NoteOutcomeId { get; init; }
    public int? AgentId { get; init; }
    public int DefaultMinCountThreshold { get; init; } = DefaultMinCount;
    public int MaxRunsPerDay { get; init; } = 200;
    public int Concurrency { get; init; } = 2;
    public IReadOnlyList<PatternKindConfig> Kinds { get; init; } = [];

    internal static bool IsConfigured =>
        McpRuntime.HostMode == McpHostMode.Http && IsEnabledFlag(Environment.GetEnvironmentVariable(EnabledEnv));

    internal WorkflowOptions ToModelWorkflowOptions() => new() {
        Enabled = true,
        ProposalsEnabled = false,
        Provider = Provider,
        ApiKey = ApiKey,
        BaseUrl = BaseUrl,
        ApiVersion = ApiVersion,
        Model = Model,
        Effort = Effort
    };

    internal static PatternOptions FromConfiguration(IConfiguration configuration, McpHostMode? hostMode = null) {
        ArgumentNullException.ThrowIfNull(configuration);
        var mode = hostMode ?? McpRuntime.HostMode;
        if (mode != McpHostMode.Http || !IsEnabledFlag(configuration[EnabledEnv])) {
            return Disabled;
        }

        var problems = new List<string>();
        var pgConn = ReadSecret(configuration, PostgresConnectionEnv);
        if (string.IsNullOrWhiteSpace(pgConn)) {
            problems.Add($"{PostgresConnectionEnv} (or {PostgresConnectionEnv}_FILE) is required");
        }

        var provider = ResolveProvider(configuration[WorkflowOptions.ProviderEnv], problems);
        var apiKey = ResolveApiKey(configuration, provider, problems);
        var baseUrl = ResolveBaseUrl(provider, configuration[WorkflowOptions.BaseUrlEnv], problems);
        var apiVersion = ReadValue(configuration[WorkflowOptions.ApiVersionEnv]);
        var model = ResolveModel(provider, configuration[ModelEnv] ?? configuration[WorkflowOptions.ModelEnv], problems);
        var defaultEffort = provider == WorkflowOptions.AnthropicProvider ? "low" : WorkflowOptions.NoEffort;
        var effort = ReadValue(configuration[WorkflowOptions.EffortEnv])?.ToLowerInvariant() ?? defaultEffort;
        if (!WorkflowOptions.Efforts.Contains(effort, StringComparer.Ordinal)) {
            problems.Add($"{WorkflowOptions.EffortEnv} must be one of {string.Join(", ", WorkflowOptions.Efforts)}");
        }

        var clientId = ReadValue(configuration[ClientIdEnv])
            ?? ReadValue(configuration[WorkflowOptions.ClientIdEnv])
            ?? ReadValue(configuration[ClientCredentialsOptions.HaloClientIdEnv]);
        if (string.IsNullOrEmpty(clientId)) {
            problems.Add($"{ClientIdEnv} (or {WorkflowOptions.ClientIdEnv} / {ClientCredentialsOptions.HaloClientIdEnv}) is required");
        }

        var clientSecret = ReadSecret(configuration, ClientSecretEnv)
            ?? ReadSecret(configuration, WorkflowOptions.ClientSecretEnv)
            ?? ReadSecret(configuration, ClientCredentialsOptions.HaloClientSecretEnv);
        if (string.IsNullOrEmpty(clientSecret)) {
            problems.Add($"{ClientSecretEnv} (or {WorkflowOptions.ClientSecretEnv} / {ClientCredentialsOptions.HaloClientSecretEnv}) is required");
        }

        var noteOutcome = ReadInt(configuration, NoteOutcomeEnv, null, 1, int.MaxValue, problems)
            ?? ReadInt(configuration, WorkflowOptions.NoteOutcomeEnv, null, 1, int.MaxValue, problems);
        if (noteOutcome is null) {
            problems.Add($"{NoteOutcomeEnv} (or {WorkflowOptions.NoteOutcomeEnv}) is required for posting private pattern notes");
        }

        var agentId = ReadInt(configuration, AgentIdEnv, null, 1, int.MaxValue, problems)
            ?? ReadInt(configuration, WorkflowOptions.AgentIdEnv, null, 1, int.MaxValue, problems);
        var minCount = ReadInt(configuration, MinCountEnv, DefaultMinCount, 1, 1000, problems) ?? DefaultMinCount;
        var maxRunsPerDay = ReadInt(configuration, MaxRunsPerDayEnv, 200, 1, 100_000, problems) ?? 200;
        var concurrency = ReadInt(configuration, ConcurrencyEnv, 2, 1, 16, problems) ?? 2;

        IReadOnlyList<PatternKindConfig> kinds;
        var configFile = ReadValue(configuration[ConfigFileEnv]);
        if (configFile is null) {
            kinds = [DefaultSolutionKind];
        } else {
            string json;
            try {
                json = File.ReadAllText(configFile);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                problems.Add($"{ConfigFileEnv}: cannot read '{configFile}' ({ex.GetType().Name})");
                json = "";
            }
            if (json.Length > 0) {
                var (parsed, parseErrors) = ParseConfig(json);
                problems.AddRange(parseErrors.Select(e => $"{ConfigFileEnv}: {e}"));
                kinds = parsed;
            } else {
                kinds = [];
            }
        }

        if (problems.Count > 0) {
            throw new InvalidOperationException(
                $"Ticket Playbooks is on ({EnabledEnv}=true) but its configuration is invalid:\n- " +
                string.Join("\n- ", problems));
        }

        return new PatternOptions {
            Enabled = true,
            PostgresConnection = pgConn!,
            Provider = provider,
            ApiKey = apiKey,
            BaseUrl = baseUrl,
            ApiVersion = apiVersion,
            Model = model,
            Effort = effort,
            ClientId = clientId!,
            ClientSecret = clientSecret!,
            NoteOutcomeId = noteOutcome ?? 0,
            AgentId = agentId,
            DefaultMinCountThreshold = minCount,
            MaxRunsPerDay = maxRunsPerDay,
            Concurrency = concurrency,
            Kinds = kinds
        };
    }

    internal static (List<PatternKindConfig> Kinds, List<string> Errors) ParseConfig(string json) {
        var errors = new List<string>();
        var kinds = new List<PatternKindConfig>();
        JsonDocument doc;
        try {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        } catch (JsonException ex) {
            errors.Add($"not valid JSON (line {ex.LineNumber + 1})");
            return (kinds, errors);
        }

        using (doc) {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("kinds", out var list) ||
                list.ValueKind != JsonValueKind.Array) {
                errors.Add("the file must be an object with a \"kinds\" array");
                return (kinds, errors);
            }
            errors.AddRange(root.EnumerateObject().Where(p => p.Name != "kinds").Select(p => $"unknown top-level field '{p.Name}'"));
            if (list.GetArrayLength() == 0) {
                errors.Add("\"kinds\" is empty");
            }
            if (list.GetArrayLength() > MaxKinds) {
                errors.Add($"at most {MaxKinds} pattern kinds are allowed");
            }
            var index = 0;
            foreach (var item in list.EnumerateArray()) {
                index++;
                if (ParseKind(item, $"kind {index}", errors) is { } kind) {
                    kinds.Add(kind);
                }
            }
            errors.AddRange(kinds.GroupBy(k => k.Name, StringComparer.Ordinal).Where(g => g.Count() > 1)
                .Select(g => $"kind name '{g.Key}' is used more than once"));
        }

        return (kinds, errors);
    }

    private static PatternKindConfig? ParseKind(JsonElement item, string where, List<string> errors) {
        if (item.ValueKind != JsonValueKind.Object) {
            errors.Add($"{where}: must be an object");
            return null;
        }
        var before = errors.Count;
        var name = ReadText(item, "name", where, errors, required: true)?.ToLowerInvariant();
        if (name is not null) {
            if (!PatternIds.IsValidKind(name)) {
                errors.Add($"{where}: name '{name}' must be 1-48 characters of a-z, 0-9, - or _, starting with a letter or digit");
            }
            where = $"kind '{name}'";
        }

        errors.AddRange(item.EnumerateObject()
            .Where(p => !KindFields.Contains(p.Name, StringComparer.Ordinal))
            .Select(p => $"{where}: unknown field '{p.Name}'"));

        var enabled = true;
        if (item.TryGetProperty("enabled", out var en)) {
            if (en.ValueKind is JsonValueKind.True or JsonValueKind.False) {
                enabled = en.GetBoolean();
            } else {
                errors.Add($"{where}: enabled must be true or false");
            }
        }

        var description = ReadText(item, "description", where, errors, required: false) ?? "";
        var learnEvents = ParseEventSet(item, "learn_events", where, [39], errors);
        var matchEvents = ParseEventSet(item, "match_events", where, [3], errors);
        var minCount = ReadJsonInt(item, "min_count", where, 1, 1000, errors);

        var defaultAction = PatternActionMode.PrivateNote;
        if (ReadText(item, "default_action", where, errors, required: false) is { } actionRaw) {
            if (!PatternIds.TryParseActionMode(actionRaw, out defaultAction)) {
                errors.Add($"{where}: default_action must be one of private_note, proposal, trigger, or suggest_only");
            }
        }

        var triggerName = ReadText(item, "trigger_name", where, errors, required: false);
        if (defaultAction == PatternActionMode.Trigger && triggerName is null) {
            errors.Add($"{where}: trigger_name is required when default_action is 'trigger'");
        }

        var scope = PatternScope.Tenant;
        if (ReadText(item, "scope", where, errors, required: false) is { } scopeRaw &&
            !PatternIds.TryParseScope(scopeRaw, out scope)) {
            errors.Add($"{where}: scope must be 'tenant' or 'client'");
        }

        var extractPrompt = ReadText(item, "extract_prompt", where, errors, required: true);
        if (extractPrompt is { Length: > MaxPromptChars }) {
            errors.Add($"{where}: extract_prompt exceeds {MaxPromptChars} characters");
        }
        var matchPrompt = ReadText(item, "match_prompt", where, errors, required: false);
        if (matchPrompt is { Length: > MaxPromptChars }) {
            errors.Add($"{where}: match_prompt exceeds {MaxPromptChars} characters");
        }

        var conditions = ParseConditions(item, where, errors);

        return errors.Count > before || name is null || extractPrompt is null
            ? null
            : new PatternKindConfig {
                Name = name,
                Enabled = enabled,
                Description = description,
                LearnEvents = learnEvents,
                MatchEvents = matchEvents,
                MinCount = minCount,
                DefaultAction = defaultAction,
                TriggerName = triggerName,
                Scope = scope,
                ExtractPrompt = extractPrompt,
                MatchPrompt = matchPrompt,
                Conditions = conditions
            };
    }

    private static HashSet<int> ParseEventSet(JsonElement item, string field, string where, int[] fallback, List<string> errors) {
        if (!item.TryGetProperty(field, out var list)) {
            return [.. fallback];
        }
        if (list.ValueKind != JsonValueKind.Array) {
            errors.Add($"{where}: {field} must be an array of ticket event names or numbers");
            return [];
        }
        var result = new HashSet<int>();
        foreach (var value in list.EnumerateArray()) {
            int? number = value.ValueKind switch {
                JsonValueKind.Number when value.TryGetInt32(out var n) && WorkflowRules.TicketEvents.Contains(n) => n,
                JsonValueKind.String when EventsByName.TryGetValue(NormalizeEventName(value.GetString() ?? ""), out var byName) => byName,
                JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && WorkflowRules.TicketEvents.Contains(s) => s,
                _ => null
            };
            if (number is { } known) {
                result.Add(known);
            } else {
                errors.Add($"{where}: {field} item {value.GetRawText()} is not a supported ticket event");
            }
        }
        return result;
    }

    private static TriggerConditions ParseConditions(JsonElement item, string where, List<string> errors) {
        if (!item.TryGetProperty("conditions", out var c)) {
            return new TriggerConditions();
        }
        if (c.ValueKind != JsonValueKind.Object) {
            errors.Add($"{where}: conditions must be an object");
            return new TriggerConditions();
        }
        errors.AddRange(c.EnumerateObject()
            .Where(p => !ConditionFields.Contains(p.Name, StringComparer.Ordinal))
            .Select(p => $"{where}: unknown condition '{p.Name}'"));
        return new TriggerConditions {
            TicketTypeIds = ParseIdSet(c, "ticket_type_ids", where, errors),
            ClientIds = ParseIdSet(c, "client_ids", where, errors),
            StatusIds = ParseIdSet(c, "status_ids", where, errors),
            PriorityIds = ParseIdSet(c, "priority_ids", where, errors),
            Teams = ParseTextSet(c, "teams", where, errors),
            Categories = ParseTextSet(c, "categories", where, errors),
            SummaryContains = ParseTextList(c, "summary_contains", where, errors)
        };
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

    private static HashSet<string>? ParseTextSet(JsonElement c, string field, string where, List<string> errors) =>
        ParseTextList(c, field, where, errors) is { } list ? new HashSet<string>(list, StringComparer.OrdinalIgnoreCase) : null;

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

    private static string ResolveProvider(string? raw, List<string> problems) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return WorkflowOptions.AnthropicProvider;
        }
        var normalized = raw.Trim().ToLowerInvariant();
        if (WorkflowOptions.Providers.Contains(normalized, StringComparer.Ordinal)) {
            return normalized;
        }
        problems.Add($"{WorkflowOptions.ProviderEnv} '{raw.Trim()}' isn't supported; use one of {string.Join(", ", WorkflowOptions.Providers)}");
        return WorkflowOptions.AnthropicProvider;
    }

    private static string ResolveApiKey(IConfiguration configuration, string provider, List<string> problems) {
        if (ReadSecret(configuration, WorkflowOptions.WorkflowApiKeyEnv) is { } generic) {
            return generic;
        }
        var fallbackEnv = WorkflowOptions.ProviderApiKeyEnv(provider);
        if (fallbackEnv is not null && ReadSecret(configuration, fallbackEnv) is { } fallback) {
            return fallback;
        }
        problems.Add(fallbackEnv is not null
            ? $"{WorkflowOptions.WorkflowApiKeyEnv} (or {fallbackEnv}) is required for AI provider '{provider}'"
            : $"{WorkflowOptions.WorkflowApiKeyEnv} is required for AI provider '{provider}'");
        return "";
    }

    private static string? ResolveBaseUrl(string provider, string? raw, List<string> problems) {
        var trimmed = ReadValue(raw);
        if (trimmed is null) {
            var fallback = WorkflowOptions.DefaultBaseUrlFor(provider);
            if (fallback is null && provider is WorkflowOptions.AzureOpenAiProvider or WorkflowOptions.OpenAiCompatibleProvider) {
                problems.Add($"{WorkflowOptions.BaseUrlEnv} is required for provider '{provider}'");
            }
            return fallback;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
             !(string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) && uri.IsLoopback))) {
            problems.Add($"{WorkflowOptions.BaseUrlEnv} must be an https URL (or http on localhost) without query, fragment or credentials");
            return null;
        }
        return trimmed.TrimEnd('/');
    }

    private static string ResolveModel(string provider, string? raw, List<string> problems) {
        var trimmed = ReadValue(raw);
        if (trimmed is null) {
            if (WorkflowOptions.DefaultModelFor(provider) is { } fallback) {
                return fallback;
            }
            problems.Add($"{ModelEnv} (or {WorkflowOptions.ModelEnv}) is required for provider '{provider}'");
            return "";
        }
        if (!WorkflowOptions.IsModelName(trimmed)) {
            problems.Add($"model '{trimmed}' isn't a valid model id");
        }
        return trimmed;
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

    private static int? ReadJsonInt(JsonElement item, string field, string where, int min, int max, List<string> errors) {
        if (!item.TryGetProperty(field, out var value)) {
            return null;
        }
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= min && n <= max) {
            return n;
        }
        errors.Add($"{where}: {field} must be an integer from {min} to {max}");
        return null;
    }

    private static int? ReadInt(IConfiguration configuration, string name, int? fallback, int min, int max, List<string> problems) {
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

    private static bool IsEnabledFlag(string? value) =>
        HttpStartupGuards.IsTruthy(value?.Trim().ToLowerInvariant());

    private static string? ReadValue(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ReadSecret(IConfiguration configuration, string name) =>
        ReadValue(SecretEnv.Get(name)) ?? ReadValue(configuration[name]);

    private static string NormalizeEventName(string name) =>
        new([.. name.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit)]);

    public override string ToString() => nameof(PatternOptions);
}
