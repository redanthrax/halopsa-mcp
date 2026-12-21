using HaloPsaMcp.Modules.HaloPsa.Catalog;

namespace HaloPsaMcp.Modules.HaloPsa.RawApi;

internal enum ApiPolicyAction {
    Allow,
    Confirm,
    Deny
}

internal sealed record ApiPolicyDecision(ApiPolicyAction Action, string Reason) {
    public string Summary => Action switch {
        ApiPolicyAction.Allow => "allowed",
        ApiPolicyAction.Confirm => "needs confirmation",
        _ => "denied: " + Reason
    };
}

internal static class ApiTiers {
    private static readonly Dictionary<string, ApiRiskTier> ByName = new(StringComparer.OrdinalIgnoreCase) {
        ["read"] = ApiRiskTier.Read,
        ["read-sensitive"] = ApiRiskTier.ReadSensitive,
        ["write"] = ApiRiskTier.Write,
        ["side-effect"] = ApiRiskTier.SideEffect,
        ["admin"] = ApiRiskTier.Admin,
        ["destructive"] = ApiRiskTier.Destructive,
        ["blocked"] = ApiRiskTier.Blocked
    };

    internal static string Names => string.Join(", ", ByName.Keys);

    internal static string Name(ApiRiskTier tier) => ByName.First(kv => kv.Value == tier).Key;

    internal static ApiRiskTier? Parse(string? name) =>
        name is not null && ByName.TryGetValue(name.Trim(), out var tier) ? tier : null;
}

/// <summary>
/// Decides whether a raw API operation runs, needs a confirmed second call, or is refused.
/// Deny patterns win, then read-only mode, then the allow list, then the tier rules.
/// </summary>
internal sealed class ApiPolicy(ApiPolicyOptions options) {
    public ApiPolicyOptions Options => options;

    public ApiPolicyDecision Evaluate(ApiOperation op, ApiRiskTier tier) {
        ArgumentNullException.ThrowIfNull(op);
        if (options.Deny.Any(p => ApiText.OpPatternMatch(p, op.Method, op.Path))) {
            return Deny($"matches {ApiPolicyOptions.DenyEnv}");
        }
        if (options.ReadOnly && op.Method != "GET") {
            return Deny($"the server is read-only ({ApiPolicyOptions.ReadOnlyEnv}=true)");
        }
        if (options.Allow.Count > 0 && !options.Allow.Any(p => ApiText.OpPatternMatch(p, op.Method, op.Path))) {
            return Deny($"not in {ApiPolicyOptions.AllowEnv}");
        }
        return tier switch {
            ApiRiskTier.Blocked => options.Allow.Any(p => ApiPolicyOptions.NamesExplicitly(p) && ApiText.OpPatternMatch(p, op.Method, op.Path))
                ? Confirm($"blocked ({op.Note ?? "blocked"}), unlocked by {ApiPolicyOptions.AllowEnv}")
                : Deny(op.Note is { } note ? note.Replace("Blocked: ", "blocked: ", StringComparison.Ordinal) : "blocked"),
            ApiRiskTier.Admin when !options.AllowAdmin =>
                Deny($"admin operations are off; the operator can set {ApiPolicyOptions.AllowAdminEnv}=true"),
            ApiRiskTier.Destructive when !options.AllowDelete =>
                Deny($"deletes are off; the operator can set {ApiPolicyOptions.AllowDeleteEnv}=true"),
            _ when tier <= options.MaxTier =>
                new ApiPolicyDecision(ApiPolicyAction.Allow, $"{ApiTiers.Name(tier)} is within {ApiPolicyOptions.MaxTierEnv} ({ApiTiers.Name(options.MaxTier)})"),
            _ => Confirm($"{ApiTiers.Name(tier)} is above {ApiPolicyOptions.MaxTierEnv} ({ApiTiers.Name(options.MaxTier)})")
        };
    }

    private static ApiPolicyDecision Deny(string reason) => new(ApiPolicyAction.Deny, reason);

    private static ApiPolicyDecision Confirm(string reason) => new(ApiPolicyAction.Confirm, reason);
}

internal sealed record ApiPolicyOptions {
    internal const string MaxTierEnv = "HALOPSA_API_MAX_TIER";
    internal const string ReadOnlyEnv = "HALOPSA_READ_ONLY";
    internal const string AllowAdminEnv = "HALOPSA_API_ALLOW_ADMIN";
    internal const string AllowDeleteEnv = "HALOPSA_API_ALLOW_DELETE";
    internal const string AllowEnv = "HALOPSA_API_ALLOW";
    internal const string DenyEnv = "HALOPSA_API_DENY";
    internal const string RequireHumanConfirmationEnv = "HALOPSA_REQUIRE_HUMAN_CONFIRMATION";

    private static readonly HashSet<string> PatternMethods = new(StringComparer.OrdinalIgnoreCase) { "*", "GET", "POST", "DELETE" };

    /// <summary>Highest tier that runs without confirmation.</summary>
    public ApiRiskTier MaxTier { get; init; } = ApiRiskTier.Write;
    public bool ReadOnly { get; init; }
    public bool AllowAdmin { get; init; }
    public bool AllowDelete { get; init; }
    public IReadOnlyList<string> Allow { get; init; } = [];
    public IReadOnlyList<string> Deny { get; init; } = [];

    /// <summary>Refuses confirm-tier writes when the MCP client can't ask the user (no elicitation).</summary>
    public bool RequireHumanConfirmation { get; init; }

    internal static ApiPolicyOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        var maxTierText = configuration[MaxTierEnv];
        var maxTier = ApiRiskTier.Write;
        if (!string.IsNullOrWhiteSpace(maxTierText)) {
            maxTier = ApiTiers.Parse(maxTierText) is { } parsed && parsed != ApiRiskTier.Blocked
                ? parsed
                : throw new InvalidOperationException(
                    $"Unknown {MaxTierEnv} '{maxTierText.Trim()}'. Supported values: read, read-sensitive, write, side-effect, admin, destructive.");
        }
        return new ApiPolicyOptions {
            MaxTier = maxTier,
            ReadOnly = ReadBool(configuration, ReadOnlyEnv),
            AllowAdmin = ReadBool(configuration, AllowAdminEnv),
            AllowDelete = ReadBool(configuration, AllowDeleteEnv),
            Allow = ReadPatterns(configuration, AllowEnv),
            Deny = ReadPatterns(configuration, DenyEnv),
            RequireHumanConfirmation = ReadBool(configuration, RequireHumanConfirmationEnv)
        };
    }

    /// <summary>True when the pattern's first path segment has no wildcard, so it names specific resources.</summary>
    internal static bool NamesExplicitly(string pattern) {
        var path = PathPart(pattern);
        var first = path.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is not null && !first.Contains('*', StringComparison.Ordinal);
    }

    private static string PathPart(string pattern) {
        var space = pattern.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? pattern : pattern[(space + 1)..];
    }

    private static bool ReadBool(IConfiguration configuration, string name) {
        var raw = configuration[name]?.Trim();
        if (string.IsNullOrEmpty(raw)) {
            return false;
        }
        return raw.ToLowerInvariant() switch {
            "true" or "1" or "yes" => true,
            "false" or "0" or "no" => false,
            _ => throw new InvalidOperationException($"{name} must be true or false, not '{raw}'.")
        };
    }

    private static List<string> ReadPatterns(IConfiguration configuration, string name) =>
        [.. (configuration[name] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => NormalizePattern(name, p))];

    private static string NormalizePattern(string name, string pattern) {
        var space = pattern.IndexOf(' ', StringComparison.Ordinal);
        var method = space < 0 ? null : pattern[..space];
        var path = (space < 0 ? pattern : pattern[(space + 1)..]).Trim();
        if (method is not null && !PatternMethods.Contains(method)) {
            throw new InvalidOperationException($"{name}: '{pattern}' has an unknown method; use GET, POST, DELETE or *.");
        }
        if (path.Length == 0 || !(path.StartsWith('/') || path.StartsWith('*')) || path.Contains(' ', StringComparison.Ordinal)) {
            throw new InvalidOperationException(
                $"{name}: '{pattern}' isn't a path glob such as /Tickets*, /Tickets/* or POST /Actions.");
        }
        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) {
            path = path[4..];
        }
        return method is null ? path : method.ToUpperInvariant() + " " + path;
    }
}
