using System.Globalization;
using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Workflow;

internal sealed partial record WorkflowOptions {
    internal const string ApiKeyEnv = "ANTHROPIC_API_KEY";
    internal const string EnabledEnv = "HALOPSA_WORKFLOW_ENABLED";
    internal const string ClientIdEnv = "HALOPSA_WORKFLOW_CLIENT_ID";
    internal const string ClientSecretEnv = "HALOPSA_WORKFLOW_CLIENT_SECRET";
    internal const string RulesFileEnv = "HALOPSA_WORKFLOW_RULES_FILE";
    internal const string NoteOutcomeEnv = "HALOPSA_WORKFLOW_NOTE_OUTCOME_ID";
    internal const string ModelEnv = "HALOPSA_WORKFLOW_MODEL";
    internal const string EffortEnv = "HALOPSA_WORKFLOW_EFFORT";
    internal const string ApproversEnv = "HALOPSA_WORKFLOW_APPROVERS";
    internal const string AgentIdEnv = "HALOPSA_WORKFLOW_AGENT_ID";
    internal const string ProposalTtlEnv = "HALOPSA_WORKFLOW_PROPOSAL_TTL_HOURS";
    internal const string MaxRunsPerDayEnv = "HALOPSA_WORKFLOW_MAX_RUNS_PER_DAY";
    internal const string ConcurrencyEnv = "HALOPSA_WORKFLOW_CONCURRENCY";
    internal const string RunTokenBudgetEnv = "HALOPSA_WORKFLOW_RUN_TOKEN_BUDGET";
    internal const string RunTimeoutEnv = "HALOPSA_WORKFLOW_RUN_TIMEOUT_SECONDS";
    internal const string PollSecondsEnv = "HALOPSA_WORKFLOW_POLL_SECONDS";

    internal const string DefaultModel = "claude-opus-5-5";
    internal const string DefaultEffort = "medium";
    internal const int MaxResponseTokens = 16_000;
    internal const int MaxTurns = 12;
    internal static readonly string[] Efforts = ["low", "medium", "high", "xhigh", "max"];

    internal static readonly WorkflowOptions Disabled = new();

    public bool Enabled { get; init; }
    public string ApiKey { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";
    public int NoteOutcomeId { get; init; }
    public string Model { get; init; } = DefaultModel;
    public string Effort { get; init; } = DefaultEffort;
    public IReadOnlySet<int> Approvers { get; init; } = new HashSet<int>();
    public int? AgentId { get; init; }
    public TimeSpan ProposalTtl { get; init; } = TimeSpan.FromHours(72);
    public int MaxRunsPerDay { get; init; } = 100;
    public int Concurrency { get; init; } = 2;
    public int RunTokenBudget { get; init; } = 150_000;
    public TimeSpan RunTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(10);
    public IReadOnlyList<WorkflowRule> Rules { get; init; } = [];

    internal static bool WorkerConfigured => McpRuntime.HostMode == McpHostMode.Http && OptedIn;

    /// <summary>An Anthropic key is set but the worker wasn't turned on with <see cref="EnabledEnv"/>.</summary>
    internal static bool ApiKeyWithoutOptIn => McpRuntime.HostMode == McpHostMode.Http && !OptedIn && SecretEnv.IsSet(ApiKeyEnv);

    private static bool OptedIn => HttpStartupGuards.IsTruthy(Environment.GetEnvironmentVariable(EnabledEnv)?.Trim().ToLowerInvariant());

    internal static WorkflowOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!WorkerConfigured) {
            return Disabled;
        }
        var problems = new List<string>();
        string Required(string name, bool secret = false) {
            var value = secret ? SecretEnv.Get(name) : configuration[name];
            if (string.IsNullOrWhiteSpace(value)) {
                problems.Add($"{name} is required");
                return "";
            }
            return value.Trim();
        }

        var apiKey = Required(ApiKeyEnv, secret: true);
        var clientId = Required(ClientIdEnv);
        var clientSecret = Required(ClientSecretEnv, secret: true);
        var rulesFile = Required(RulesFileEnv);
        var noteOutcome = ReadInt(configuration, NoteOutcomeEnv, null, 1, int.MaxValue, problems);
        if (noteOutcome is null && string.IsNullOrWhiteSpace(configuration[NoteOutcomeEnv])) {
            problems.Add($"{NoteOutcomeEnv} is required (the id of the outcome used for private notes, e.g. \"Private Note\")");
        }
        if (!HaloPsaWebhookEndpoint.IsEnabled) {
            problems.Add($"{HaloPsaWebhookEndpoint.WebhookSecretEnv} is required: the worker reads events the HaloPSA webhook delivers");
        }
        var model = configuration[ModelEnv] is { Length: > 0 } m ? m.Trim() : DefaultModel;
        if (!IsModelName(model)) {
            problems.Add($"{ModelEnv} '{model}' isn't a model id such as {DefaultModel}");
        }
        var effort = configuration[EffortEnv] is { Length: > 0 } e ? e.Trim().ToLowerInvariant() : DefaultEffort;
        if (!Efforts.Contains(effort, StringComparer.Ordinal)) {
            problems.Add($"{EffortEnv} must be one of {string.Join(", ", Efforts)}");
        }

        var options = new WorkflowOptions {
            Enabled = true,
            ApiKey = apiKey,
            ClientId = clientId,
            ClientSecret = clientSecret,
            NoteOutcomeId = noteOutcome ?? 0,
            Model = model,
            Effort = effort,
            Approvers = ParseApprovers(configuration[ApproversEnv], problems),
            AgentId = ReadInt(configuration, AgentIdEnv, null, 1, int.MaxValue, problems),
            ProposalTtl = TimeSpan.FromHours(ReadInt(configuration, ProposalTtlEnv, 72, 1, 24 * 30, problems) ?? 72),
            MaxRunsPerDay = ReadInt(configuration, MaxRunsPerDayEnv, 100, 1, 100_000, problems) ?? 100,
            Concurrency = ReadInt(configuration, ConcurrencyEnv, 2, 1, 16, problems) ?? 2,
            RunTokenBudget = ReadInt(configuration, RunTokenBudgetEnv, 150_000, 10_000, 2_000_000, problems) ?? 150_000,
            RunTimeout = TimeSpan.FromSeconds(ReadInt(configuration, RunTimeoutEnv, 120, 10, 900, problems) ?? 120),
            PollInterval = TimeSpan.FromSeconds(ReadInt(configuration, PollSecondsEnv, 10, 1, 300, problems) ?? 10),
            Rules = rulesFile.Length > 0 ? LoadRules(rulesFile, problems) : []
        };
        return problems.Count == 0
            ? options
            : throw new InvalidOperationException(
                $"The workflow worker is on ({EnabledEnv}=true) but its configuration is invalid:\n- " + string.Join("\n- ", problems));
    }

    public override string ToString() => nameof(WorkflowOptions);

    private static List<WorkflowRule> LoadRules(string path, List<string> problems) {
        string text;
        try {
            text = File.ReadAllText(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            problems.Add($"{RulesFileEnv}: can't read '{path}' ({ex.GetType().Name})");
            return [];
        }
        var (rules, errors) = WorkflowRules.Parse(text);
        problems.AddRange(errors.Select(e => $"{RulesFileEnv}: {e}"));
        return rules;
    }

    private static HashSet<int> ParseApprovers(string? raw, List<string> problems) {
        var result = new HashSet<int>();
        foreach (var part in (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0) {
                result.Add(id);
            } else {
                problems.Add($"{ApproversEnv}: '{part}' isn't an agent id (comma-separated positive integers)");
            }
        }
        return result;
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

    internal static bool IsModelName(string? model) => model is not null && ModelPattern().IsMatch(model);

    [GeneratedRegex("^[a-z0-9][a-z0-9.\\-]{2,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex ModelPattern();
}
