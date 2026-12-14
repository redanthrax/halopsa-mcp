using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HaloPsaMcp.Modules.Patterns;

internal enum PatternStatus {
    Active,
    Pinned,
    Disabled
}

internal enum PatternActionMode {
    PrivateNote,
    Proposal,
    Trigger,
    SuggestOnly
}

internal enum PatternScope {
    Tenant,
    Client
}

internal sealed record PatternRecord {
    internal const int MaxSampleTickets = 20;

    public required string Id { get; init; }
    public required string Tenant { get; init; }
    public required string Kind { get; init; }
    public required string Fingerprint { get; init; }
    public required string Title { get; init; }
    public required string ProblemSummary { get; init; }
    public required string Guidance { get; init; }
    public string? Category1 { get; init; }
    public int? TicketTypeId { get; init; }
    public string? Team { get; init; }
    public int? ClientId { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public JsonObject? Metadata { get; init; }
    public int MatchCount { get; init; } = 1;
    public int? MinCount { get; init; }
    public PatternActionMode ActionMode { get; init; } = PatternActionMode.PrivateNote;
    public string? TriggerName { get; init; }
    public PatternStatus Status { get; init; } = PatternStatus.Active;
    public IReadOnlyList<int> SampleTicketIds { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? LastMatchedAt { get; init; }

    internal int EffectiveMinCount(int defaultMinCount) => MinCount ?? defaultMinCount;

    internal bool IsReadyToApply(int defaultMinCount) =>
        Status == PatternStatus.Pinned ||
        (Status == PatternStatus.Active && MatchCount >= EffectiveMinCount(defaultMinCount));
}

internal sealed record PatternQuery(
    string? Kind,
    PatternStatus? Status,
    int? MinCount,
    int? ClientId,
    string? Search,
    int Limit);

internal sealed record PatternCandidateQuery(
    string Kind,
    int? ClientId,
    string? Category1,
    int? TicketTypeId,
    string? Team,
    string SearchText,
    int Limit,
    bool ReadyOnly,
    int DefaultMinCount);

internal static partial class PatternIds {
    internal const string Prefix = "pat_";

    internal static string NewId() => Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    internal static bool IsValid(string? id) => id is not null && IdPattern().IsMatch(id);

    internal static bool IsValidKind(string? kind) => kind is not null && KindPattern().IsMatch(kind);

    internal static string NormalizeFingerprint(string raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return "pattern-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        }
        var sb = new StringBuilder(Math.Min(raw.Length, 96));
        foreach (var c in raw.Trim().ToLowerInvariant()) {
            if (char.IsAsciiLetterOrDigit(c)) {
                sb.Append(c);
            } else if (sb.Length > 0 && sb[^1] != '-') {
                sb.Append('-');
            }
            if (sb.Length >= 96) {
                break;
            }
        }
        var result = sb.ToString().Trim('-');
        return result.Length > 0 ? result : "pattern-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    }

    internal static string FormatActionMode(PatternActionMode mode) => mode switch {
        PatternActionMode.PrivateNote => "private_note",
        PatternActionMode.Proposal => "proposal",
        PatternActionMode.Trigger => "trigger",
        _ => "suggest_only"
    };

    internal static bool TryParseActionMode(string? raw, out PatternActionMode mode) {
        switch (raw?.Trim().ToLowerInvariant()) {
            case "private_note":
                mode = PatternActionMode.PrivateNote;
                return true;
            case "proposal":
                mode = PatternActionMode.Proposal;
                return true;
            case "trigger":
                mode = PatternActionMode.Trigger;
                return true;
            case "suggest_only":
                mode = PatternActionMode.SuggestOnly;
                return true;
            default:
                mode = PatternActionMode.PrivateNote;
                return false;
        }
    }

    internal static string FormatStatus(PatternStatus status) => status switch {
        PatternStatus.Pinned => "pinned",
        PatternStatus.Disabled => "disabled",
        _ => "active"
    };

    internal static bool TryParseStatus(string? raw, out PatternStatus status) {
        switch (raw?.Trim().ToLowerInvariant()) {
            case "active":
                status = PatternStatus.Active;
                return true;
            case "pinned":
                status = PatternStatus.Pinned;
                return true;
            case "disabled":
                status = PatternStatus.Disabled;
                return true;
            default:
                status = PatternStatus.Active;
                return false;
        }
    }

    internal static string FormatScope(PatternScope scope) => scope == PatternScope.Client ? "client" : "tenant";

    internal static bool TryParseScope(string? raw, out PatternScope scope) {
        switch (raw?.Trim().ToLowerInvariant()) {
            case "tenant":
                scope = PatternScope.Tenant;
                return true;
            case "client":
                scope = PatternScope.Client;
                return true;
            default:
                scope = PatternScope.Tenant;
                return false;
        }
    }

    internal static IReadOnlyList<int> AppendSampleTicket(IReadOnlyList<int> existing, int? ticketId) {
        if (ticketId is not > 0) {
            return existing;
        }
        var id = ticketId.Value;
        var updated = existing.Where(x => x != id).Append(id).ToList();
        return updated.Count > PatternRecord.MaxSampleTickets
            ? updated[^PatternRecord.MaxSampleTickets..]
            : updated;
    }

    internal static IReadOnlyList<string> MergeTags(IReadOnlyList<string> existing, IReadOnlyList<string>? added) {
        if (added is null || added.Count == 0) {
            return existing;
        }
        return [.. existing.Concat(added)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Take(20)];
    }

    [GeneratedRegex("^pat_[0-9a-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,47}$", RegexOptions.CultureInvariant)]
    private static partial Regex KindPattern();
}
