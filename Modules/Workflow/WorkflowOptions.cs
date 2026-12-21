using System.Globalization;
using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Workflow;

internal sealed partial record WorkflowOptions {
    internal const string ApiKeyEnv = "ANTHROPIC_API_KEY";
    internal const string WorkflowApiKeyEnv = "HALOPSA_WORKFLOW_API_KEY";
    internal const string OpenAiApiKeyEnv = "OPENAI_API_KEY";
    internal const string AzureOpenAiApiKeyEnv = "AZURE_OPENAI_API_KEY";
    internal const string GitHubTokenEnv = "GITHUB_TOKEN";
    internal const string GeminiApiKeyEnv = "GEMINI_API_KEY";
    internal const string ProviderEnv = "HALOPSA_WORKFLOW_PROVIDER";
    internal const string BaseUrlEnv = "HALOPSA_WORKFLOW_BASE_URL";
    internal const string ApiVersionEnv = "HALOPSA_WORKFLOW_API_VERSION";
    internal const string EnabledEnv = "HALOPSA_WORKFLOW_ENABLED";
    internal const string ProposalsEnabledEnv = "HALOPSA_PROPOSALS_ENABLED";
    internal const string ClientIdEnv = "HALOPSA_WORKFLOW_CLIENT_ID";
    internal const string ClientSecretEnv = "HALOPSA_WORKFLOW_CLIENT_SECRET";
    internal const string RulesFileEnv = "HALOPSA_WORKFLOW_RULES_FILE";
    internal const string NoteOutcomeEnv = "HALOPSA_WORKFLOW_NOTE_OUTCOME_ID";
    internal const string ModelEnv = "HALOPSA_WORKFLOW_MODEL";
    internal const string EffortEnv = "HALOPSA_WORKFLOW_EFFORT";
    internal const string ApproversEnv = "HALOPSA_WORKFLOW_APPROVERS";
    internal const string AgentIdEnv = "HALOPSA_WORKFLOW_AGENT_ID";
    internal const string ApprovalApplicationsEnv = "HALOPSA_WORKFLOW_APPROVAL_APPLICATIONS";
    internal const string AgentWebApplication = "nethelpdesk-agent-web-application";
    internal const string ProposalTtlEnv = "HALOPSA_WORKFLOW_PROPOSAL_TTL_HOURS";
    internal const string MaxRunsPerDayEnv = "HALOPSA_WORKFLOW_MAX_RUNS_PER_DAY";
    internal const string ConcurrencyEnv = "HALOPSA_WORKFLOW_CONCURRENCY";
    internal const string RunTokenBudgetEnv = "HALOPSA_WORKFLOW_RUN_TOKEN_BUDGET";
    internal const string RunTimeoutEnv = "HALOPSA_WORKFLOW_RUN_TIMEOUT_SECONDS";
    internal const string PollSecondsEnv = "HALOPSA_WORKFLOW_POLL_SECONDS";

    internal const string AnthropicProvider = "anthropic";
    internal const string OpenAiProvider = "openai";
    internal const string AzureOpenAiProvider = "azure-openai";
    internal const string GitHubModelsProvider = "github-models";
    internal const string GeminiProvider = "gemini";
    internal const string OpenAiCompatibleProvider = "openai-compatible";

    internal static readonly string[] Providers = [
        AnthropicProvider, OpenAiProvider, AzureOpenAiProvider, GitHubModelsProvider, GeminiProvider, OpenAiCompatibleProvider
    ];

    internal const string DefaultModel = "claude-opus-5-5";
    internal const string DefaultOpenAiModel = "gpt-5";
    internal const string DefaultGitHubModel = "openai/gpt-5";
    internal const string DefaultGeminiModel = "gemini-2.5-pro";
    internal const string DefaultEffort = "medium";
    internal const string NoEffort = "none";
    internal const int MaxResponseTokens = 16_000;
    internal const int MaxTurns = 12;
    internal static readonly string[] Efforts = [NoEffort, "low", "medium", "high", "xhigh", "max"];

    internal static readonly WorkflowOptions Disabled = new();

    public bool Enabled { get; init; }
    public bool ProposalsEnabled { get; init; }
    public string Provider { get; init; } = AnthropicProvider;
    public string ApiKey { get; init; } = "";
    public string? BaseUrl { get; init; }
    public string? ApiVersion { get; init; }
    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";
    public int NoteOutcomeId { get; init; }
    public string Model { get; init; } = DefaultModel;
    public string Effort { get; init; } = DefaultEffort;
    public IReadOnlySet<int> Approvers { get; init; } = new HashSet<int>();

    /// <summary>HaloPSA applications (an action's <c>actionby_application_id</c>) whose approval notes count as a person's.</summary>
    public IReadOnlySet<string> ApprovalApplications { get; init; } = DefaultApprovalApplications();
    public int? AgentId { get; init; }
    public TimeSpan ProposalTtl { get; init; } = TimeSpan.FromHours(72);
    public int MaxRunsPerDay { get; init; } = 100;
    public int Concurrency { get; init; } = 2;
    public int RunTokenBudget { get; init; } = 150_000;
    public TimeSpan RunTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(10);
    public IReadOnlyList<WorkflowRule> Rules { get; init; } = [];

    internal static bool WorkerConfigured => McpRuntime.HostMode == McpHostMode.Http && OptedIn;

    internal static bool ProposalsConfigured => McpRuntime.HostMode == McpHostMode.Http && (OptedIn || ProposalsOptedIn);

    /// <summary>A workflow model API key is set but the worker wasn't turned on with <see cref="EnabledEnv"/>.</summary>
    internal static bool ApiKeyWithoutOptIn =>
        McpRuntime.HostMode == McpHostMode.Http && !OptedIn && (SecretEnv.IsSet(WorkflowApiKeyEnv) || SecretEnv.IsSet(ApiKeyEnv));

    private static bool OptedIn => HttpStartupGuards.IsTruthy(Environment.GetEnvironmentVariable(EnabledEnv)?.Trim().ToLowerInvariant());

    private static bool ProposalsOptedIn => HttpStartupGuards.IsTruthy(Environment.GetEnvironmentVariable(ProposalsEnabledEnv)?.Trim().ToLowerInvariant());

    internal static WorkflowOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        var workerOn = WorkerConfigured;
        var proposalsOn = ProposalsConfigured ||
            (McpRuntime.HostMode == McpHostMode.Http && HttpStartupGuards.IsTruthy(configuration[ProposalsEnabledEnv]?.Trim().ToLowerInvariant()));
        if (!workerOn && !proposalsOn) {
            return Disabled;
        }
        var problems = new List<string>();
        string Required(string name, bool secret = false, string? fallbackEnv = null) {
            var value = secret ? SecretEnv.Get(name) : configuration[name];
            if (string.IsNullOrWhiteSpace(value) && fallbackEnv is not null) {
                value = secret ? SecretEnv.Get(fallbackEnv) : configuration[fallbackEnv];
            }
            if (string.IsNullOrWhiteSpace(value)) {
                problems.Add(fallbackEnv is null ? $"{name} is required" : $"{name} (or {fallbackEnv}) is required");
                return "";
            }
            return value.Trim();
        }

        var clientId = Required(ClientIdEnv, fallbackEnv: workerOn ? null : ClientCredentialsOptions.HaloClientIdEnv);
        var clientSecret = Required(ClientSecretEnv, secret: true, fallbackEnv: workerOn ? null : ClientCredentialsOptions.HaloClientSecretEnv);
        var noteOutcome = ReadInt(configuration, NoteOutcomeEnv, null, 1, int.MaxValue, problems);
        if (noteOutcome is null && string.IsNullOrWhiteSpace(configuration[NoteOutcomeEnv])) {
            problems.Add($"{NoteOutcomeEnv} is required (the id of the outcome used for private notes, e.g. \"Private Note\")");
        }

        if (!workerOn) {
            var standalone = new WorkflowOptions {
                Enabled = false,
                ProposalsEnabled = true,
                Provider = "standalone",
                Model = "none",
                ClientId = clientId,
                ClientSecret = clientSecret,
                NoteOutcomeId = noteOutcome ?? 0,
                Approvers = ParseApprovers(configuration[ApproversEnv], problems),
                ApprovalApplications = ParseApprovalApplications(configuration[ApprovalApplicationsEnv]),
                AgentId = ReadInt(configuration, AgentIdEnv, null, 1, int.MaxValue, problems),
                ProposalTtl = TimeSpan.FromHours(ReadInt(configuration, ProposalTtlEnv, 72, 1, 24 * 30, problems) ?? 72),
                Concurrency = ReadInt(configuration, ConcurrencyEnv, 2, 1, 16, problems) ?? 2,
                PollInterval = TimeSpan.FromSeconds(ReadInt(configuration, PollSecondsEnv, 10, 1, 300, problems) ?? 10)
            };
            return problems.Count == 0
                ? standalone
                : throw new InvalidOperationException(
                    $"The standalone proposal engine is on ({ProposalsEnabledEnv}=true) but its configuration is invalid:\n- " + string.Join("\n- ", problems));
        }

        var provider = ResolveProvider(configuration[ProviderEnv], problems);
        var apiKey = ResolveApiKey(provider, problems);
        var baseUrl = ResolveBaseUrl(provider, configuration[BaseUrlEnv], problems);
        var apiVersion = configuration[ApiVersionEnv] is { Length: > 0 } av ? av.Trim() : null;
        var rulesFile = Required(RulesFileEnv);
        if (!HaloPsaWebhookEndpoint.IsEnabled) {
            problems.Add($"{HaloPsaWebhookEndpoint.WebhookSecretEnv} is required: the worker reads events the HaloPSA webhook delivers");
        }
        var model = ResolveModel(provider, configuration[ModelEnv], problems);
        var defaultEffort = provider == AnthropicProvider ? DefaultEffort : NoEffort;
        var effort = configuration[EffortEnv] is { Length: > 0 } e ? e.Trim().ToLowerInvariant() : defaultEffort;
        if (!Efforts.Contains(effort, StringComparer.Ordinal)) {
            problems.Add($"{EffortEnv} must be one of {string.Join(", ", Efforts)}");
        }

        var options = new WorkflowOptions {
            Enabled = true,
            ProposalsEnabled = true,
            Provider = provider,
            ApiKey = apiKey,
            BaseUrl = baseUrl,
            ApiVersion = apiVersion,
            ClientId = clientId,
            ClientSecret = clientSecret,
            NoteOutcomeId = noteOutcome ?? 0,
            Model = model,
            Effort = effort,
            Approvers = ParseApprovers(configuration[ApproversEnv], problems),
            ApprovalApplications = ParseApprovalApplications(configuration[ApprovalApplicationsEnv]),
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

    internal static string? ProviderApiKeyEnv(string provider) => provider switch {
        AnthropicProvider => ApiKeyEnv,
        OpenAiProvider => OpenAiApiKeyEnv,
        AzureOpenAiProvider => AzureOpenAiApiKeyEnv,
        GitHubModelsProvider => GitHubTokenEnv,
        GeminiProvider => GeminiApiKeyEnv,
        _ => null
    };

    internal static string? DefaultModelFor(string provider) => provider switch {
        AnthropicProvider => DefaultModel,
        OpenAiProvider => DefaultOpenAiModel,
        GitHubModelsProvider => DefaultGitHubModel,
        GeminiProvider => DefaultGeminiModel,
        _ => null
    };

    internal static string? DefaultBaseUrlFor(string provider) => provider switch {
        OpenAiProvider => "https://api.openai.com/v1",
        GitHubModelsProvider => "https://models.github.ai/inference",
        GeminiProvider => "https://generativelanguage.googleapis.com/v1beta/openai",
        _ => null
    };

    private static string ResolveProvider(string? raw, List<string> problems) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return AnthropicProvider;
        }
        var normalized = raw.Trim().ToLowerInvariant();
        if (Providers.Contains(normalized, StringComparer.Ordinal)) {
            return normalized;
        }
        problems.Add($"{ProviderEnv} '{raw.Trim()}' isn't supported; use one of {string.Join(", ", Providers)}");
        return AnthropicProvider;
    }

    private static string ResolveApiKey(string provider, List<string> problems) {
        var generic = SecretEnv.Get(WorkflowApiKeyEnv);
        if (!string.IsNullOrWhiteSpace(generic)) {
            return generic.Trim();
        }
        var fallbackEnv = ProviderApiKeyEnv(provider);
        if (fallbackEnv is not null) {
            var fallback = SecretEnv.Get(fallbackEnv);
            if (!string.IsNullOrWhiteSpace(fallback)) {
                return fallback.Trim();
            }
            problems.Add($"{WorkflowApiKeyEnv} (or {fallbackEnv}) is required for provider '{provider}'");
        } else {
            problems.Add($"{WorkflowApiKeyEnv} is required for provider '{provider}'");
        }
        return "";
    }

    private static string? ResolveBaseUrl(string provider, string? raw, List<string> problems) {
        var trimmed = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        if (trimmed is null) {
            var fallback = DefaultBaseUrlFor(provider);
            if (fallback is null && provider is AzureOpenAiProvider or OpenAiCompatibleProvider) {
                problems.Add($"{BaseUrlEnv} is required for provider '{provider}'");
            }
            return fallback;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                && !(string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) && uri.IsLoopback))) {
            problems.Add($"{BaseUrlEnv} must be an https URL (or http on localhost) without query, fragment or credentials");
            return null;
        }
        return trimmed.TrimEnd('/');
    }

    private static string ResolveModel(string provider, string? raw, List<string> problems) {
        if (string.IsNullOrWhiteSpace(raw)) {
            if (DefaultModelFor(provider) is { } fallback) {
                return fallback;
            }
            problems.Add($"{ModelEnv} is required for provider '{provider}'");
            return "";
        }
        var model = raw.Trim();
        if (!IsModelName(model)) {
            problems.Add($"{ModelEnv} '{model}' isn't a valid model id");
        }
        return model;
    }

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

    private static HashSet<string> DefaultApprovalApplications() => new(StringComparer.OrdinalIgnoreCase) { AgentWebApplication };

    private static HashSet<string> ParseApprovalApplications(string? raw) {
        var names = (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return names.Length == 0 ? DefaultApprovalApplications() : new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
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

    internal static bool IsModelName(string? model) =>
        model is not null
        && ModelPattern().IsMatch(model)
        && !model.Contains("..", StringComparison.Ordinal)
        && !model.Contains("//", StringComparison.Ordinal);

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9._:/\\-]{1,120}$", RegexOptions.CultureInvariant)]
    private static partial Regex ModelPattern();
}
