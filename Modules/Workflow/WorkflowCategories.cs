using System.Globalization;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Workflow;

/// <summary>Checks proposed category_N and team values against HaloPSA's reference lists, reading each list at most once per run.</summary>
internal sealed class WorkflowCategories(WorkflowHalo halo) {
    internal const int MaxSuggestions = 5;
    internal const string Separator = ">";

    private readonly Dictionary<int, CategoryList> _lists = [];
    private CategoryList? _teams;

    private sealed record CategoryList(IReadOnlyList<string>? Values, string? Error);

    public async Task<(ProposedChanges? Changes, string? Problem)> CheckAsync(ProposedChanges changes, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(changes);
        string?[] proposed = [changes.Category1, changes.Category2, changes.Category3, changes.Category4];
        var resolved = new string?[proposed.Length];
        var categoryProblems = new List<string>();
        foreach (var index in Enumerable.Range(0, proposed.Length).Where(i => proposed[i] is not null)) {
            var number = index + 1;
            var list = await ListAsync(number, cancellationToken).ConfigureAwait(false);
            var (value, problem) = Resolve(number, proposed[index]!, list);
            resolved[index] = value;
            if (problem is not null) {
                categoryProblems.Add(problem);
            }
        }

        string? resolvedTeam = null;
        string? teamProblem = null;
        if (changes.Team is { } proposedTeam) {
            var teams = await TeamsAsync(cancellationToken).ConfigureAwait(false);
            (resolvedTeam, teamProblem) = ResolveTeam(proposedTeam, teams);
        }

        if (categoryProblems.Count == 0 && teamProblem is null) {
            return (changes with {
                Category1 = resolved[0],
                Category2 = resolved[1],
                Category3 = resolved[2],
                Category4 = resolved[3],
                Team = resolvedTeam
            }, null);
        }

        var problems = new List<string>(categoryProblems);
        if (categoryProblems.Count > 0) {
            if (SplitHint(proposed, _lists.TryGetValue(1, out var first) ? first : null) is { } hint) {
                problems.Add(hint);
            }
            problems.Add("Each category_N is a separate HaloPSA list; a nested category is one value 'Parent>Child' in one field. " +
                         "Take values from list_lookups kind=category list=N, or leave the field out.");
        }
        if (teamProblem is not null) {
            problems.Add(teamProblem);
        }
        return (null, string.Join(" ", problems));
    }

    private async Task<CategoryList> TeamsAsync(CancellationToken cancellationToken) {
        if (_teams is { } cached) {
            return cached;
        }
        try {
            _teams = new CategoryList(await halo.RunReferenceAsync(c => HaloPsaMcpTools.TeamValuesAsync(c, cancellationToken), cancellationToken)
                .ConfigureAwait(false), null);
        } catch (HaloPsaApiException ex) {
            var status = ex.StatusCode is { } code ? ((int)code).ToString(CultureInfo.InvariantCulture) : "error";
            _teams = new CategoryList(null, status);
        }
        return _teams;
    }

    private static (string? Value, string? Problem) ResolveTeam(string proposed, CategoryList list) {
        if (list.Values is not { } values) {
            return (null, $"changes.team: HaloPSA's team list couldn't be read ({list.Error}), so '{proposed}' can't be checked; leave team out.");
        }
        if (values.Count == 0) {
            return (null, "changes.team: HaloPSA has no active teams; leave team out.");
        }
        var key = CollapseSpaces(proposed);
        if (values.FirstOrDefault(v => string.Equals(CollapseSpaces(v), key, StringComparison.OrdinalIgnoreCase)) is { } match) {
            return (match, null);
        }
        var closest = Closest(proposed, values);
        return (null, $"changes.team '{proposed}' isn't an active HaloPSA team." +
                      (closest.Count > 0 ? $" Closest values: {string.Join(", ", closest.Select(v => $"'{v}'"))}." : "") +
                      " Take values from list_lookups kind=team, or leave team out.");
    }

    private static string CollapseSpaces(string value) =>
        string.Join(' ', value.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private async Task<CategoryList> ListAsync(int number, CancellationToken cancellationToken) {
        if (_lists.TryGetValue(number, out var cached)) {
            return cached;
        }
        CategoryList list;
        try {
            list = new CategoryList(await halo.RunReferenceAsync(c => HaloPsaMcpTools.CategoryValuesAsync(c, number, cancellationToken), cancellationToken)
                .ConfigureAwait(false), null);
        } catch (HaloPsaApiException ex) {
            var status = ex.StatusCode is { } code ? ((int)code).ToString(CultureInfo.InvariantCulture) : "error";
            list = new CategoryList(null, status);
        }
        _lists[number] = list;
        return list;
    }

    private static (string? Value, string? Problem) Resolve(int number, string proposed, CategoryList list) {
        var field = $"changes.category_{number.ToString(CultureInfo.InvariantCulture)}";
        if (list.Values is not { } values) {
            return (null, $"{field}: HaloPSA's category list {number} couldn't be read ({list.Error}), so '{proposed}' can't be checked; leave it out.");
        }
        if (values.Count == 0) {
            return (null, $"{field}: HaloPSA's category list {number} has no values; leave category_{number} out.");
        }
        var key = Normalize(proposed);
        if (values.FirstOrDefault(v => string.Equals(Normalize(v), key, StringComparison.OrdinalIgnoreCase)) is { } match) {
            return (match, null);
        }
        var closest = Closest(proposed, values);
        return (null, $"{field} '{proposed}' isn't a value in HaloPSA's category list {number}." +
                      (closest.Count > 0 ? $" Closest values: {string.Join(", ", closest.Select(v => $"'{v}'"))}." : ""));
    }

    private static string? SplitHint(string?[] proposed, CategoryList? first) {
        var parts = proposed.TakeWhile(p => p is not null).ToList();
        if (parts.Count < 2 || first?.Values is not { } values) {
            return null;
        }
        var joined = Normalize(string.Join(Separator, parts));
        return values.FirstOrDefault(v => string.Equals(Normalize(v), joined, StringComparison.OrdinalIgnoreCase)) is { } nested
            ? $"category_1 to category_{parts.Count} together match '{nested}' in list 1: set category_1 to '{nested}' and leave the others out."
            : null;
    }

    internal static IReadOnlyList<string> Closest(string proposed, IReadOnlyList<string> values) {
        var key = Normalize(proposed).ToLowerInvariant();
        var leaf = key.Split(Separator)[^1];
        return [.. values
            .Select(v => (Value: v, Key: Normalize(v).ToLowerInvariant()))
            .Select(v => (v.Value, Rank: Rank(v.Key, key, leaf), Distance: Math.Min(Distance(v.Key, key), Distance(v.Key.Split(Separator)[^1], leaf))))
            .OrderBy(v => v.Rank)
            .ThenBy(v => v.Distance)
            .ThenBy(v => v.Value, StringComparer.OrdinalIgnoreCase)
            .Select(v => v.Value)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxSuggestions)];
    }

    private static int Rank(string value, string key, string leaf) {
        if (value.StartsWith(key, StringComparison.Ordinal)) {
            return 0;
        }
        if (value.Contains(key, StringComparison.Ordinal)) {
            return 1;
        }
        return value.Split(Separator).Contains(leaf, StringComparer.Ordinal) ? 2 : 3;
    }

    private static string Normalize(string value) =>
        string.Join(Separator, value.Split(Separator).Select(p => string.Join(' ', p.Split(' ', StringSplitOptions.RemoveEmptyEntries))));

    internal static int Distance(string a, string b) {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) {
            previous[j] = j;
        }
        for (var i = 1; i <= a.Length; i++) {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++) {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
