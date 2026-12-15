namespace HaloPsaMcp.Modules.Patterns;

/// <summary>Thread-safe in-memory <see cref="IPatternStore"/> for unit tests and local dry runs.</summary>
internal sealed class MemoryPatternStore(TimeProvider clock) : IPatternStore {
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TenantData> _tenants = new(StringComparer.Ordinal);

    private sealed class TenantData {
        public Dictionary<string, PatternRecord> Patterns { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Observations { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Applications { get; } = new(StringComparer.Ordinal);
        public Dictionary<DateOnly, int> DailyRuns { get; } = [];
    }

    public string Backend => "memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<bool> CheckHealthAsync(CancellationToken cancellationToken) => Task.FromResult(true);

    public Task<PatternRecord?> GetAsync(string tenant, string id, CancellationToken cancellationToken) {
        lock (_gate) {
            return Task.FromResult(Tenant(tenant).Patterns.GetValueOrDefault(id));
        }
    }

    public Task<IReadOnlyList<PatternRecord>> ListAsync(string tenant, PatternQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate) {
            var q = query.Search?.Trim();
            IReadOnlyList<PatternRecord> rows = [.. Tenant(tenant).Patterns.Values
                .Where(p => string.IsNullOrEmpty(query.Kind) || string.Equals(p.Kind, query.Kind, StringComparison.Ordinal))
                .Where(p => query.Status is not { } s || p.Status == s)
                .Where(p => query.MinCount is not { } mc || p.MatchCount >= mc)
                .Where(p => query.ClientId is not { } cid || p.ClientId == cid)
                .Where(p => string.IsNullOrEmpty(q) || MatchesText(p, q))
                .OrderByDescending(p => p.Status == PatternStatus.Pinned)
                .ThenByDescending(p => p.MatchCount)
                .ThenByDescending(p => p.UpdatedAt)
                .Take(query.Limit)];
            return Task.FromResult(rows);
        }
    }

    public Task<IReadOnlyList<string>> ListActiveKindsAsync(
        string tenant, bool readyOnly, int defaultMinCount, CancellationToken cancellationToken) {
        lock (_gate) {
            IReadOnlyList<string> kinds = [.. Tenant(tenant).Patterns.Values
                .Where(p => p.Status != PatternStatus.Disabled)
                .Where(p => !readyOnly || p.IsReadyToApply(defaultMinCount))
                .Select(p => p.Kind)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(k => k, StringComparer.Ordinal)];
            return Task.FromResult(kinds);
        }
    }

    public Task<IReadOnlyList<PatternRecord>> SearchCandidatesAsync(string tenant, PatternCandidateQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        lock (_gate) {
            var tokens = PatternSearch.ExtractTokens(query.SearchText);
            var minHits = PatternSearch.MinRequiredTokenHits(tokens.Length);
            if (query.RequireRelevance && tokens.Length == 0 && string.IsNullOrWhiteSpace(query.Category1)) {
                return Task.FromResult<IReadOnlyList<PatternRecord>>([]);
            }
            IReadOnlyList<PatternRecord> rows = [.. Tenant(tenant).Patterns.Values
                .Where(p => string.Equals(p.Kind, query.Kind, StringComparison.Ordinal))
                .Where(p => p.Status != PatternStatus.Disabled)
                .Where(p => !query.ReadyOnly || p.IsReadyToApply(query.DefaultMinCount))
                .Where(p => query.IncludeAllClients || p.ClientId is null || (query.ClientId is { } cid && p.ClientId == cid))
                .Select(p => (Pattern: p, Lexical: LexicalHits(p, tokens), TitleHits: TitleHits(p, tokens)))
                .Where(x => !query.RequireRelevance
                    || (tokens.Length > 0 && x.Lexical >= minHits)
                    || (tokens.Length == 0 && !string.IsNullOrEmpty(query.Category1)
                        && string.Equals(x.Pattern.Category1, query.Category1, StringComparison.OrdinalIgnoreCase)))
                .Select(x => (x.Pattern, Score: Score(x.Pattern, query, x.Lexical, x.TitleHits)))
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Pattern.Status == PatternStatus.Pinned)
                .ThenByDescending(x => x.Pattern.MatchCount)
                .ThenByDescending(x => x.Pattern.UpdatedAt)
                .Take(query.Limit)
                .Select(x => x.Pattern)];
            return Task.FromResult(rows);
        }
    }

    public Task<PatternRecord> UpsertAsync(string tenant, PatternRecord pattern, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(pattern);
        var now = clock.GetUtcNow();
        lock (_gate) {
            var state = Tenant(tenant);
            var existing = state.Patterns.TryGetValue(pattern.Id, out var byId)
                ? byId
                : state.Patterns.Values.FirstOrDefault(p =>
                    p.Kind == pattern.Kind && p.Fingerprint == pattern.Fingerprint && p.ClientId == pattern.ClientId);
            var saved = existing is null
                ? pattern with {
                    Tenant = tenant,
                    CreatedAt = pattern.CreatedAt == default ? now : pattern.CreatedAt,
                    UpdatedAt = now
                }
                : pattern with {
                    Id = existing.Id,
                    Tenant = tenant,
                    CreatedAt = existing.CreatedAt,
                    UpdatedAt = now,
                    LastMatchedAt = pattern.LastMatchedAt ?? existing.LastMatchedAt
                };
            state.Patterns[saved.Id] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task<(PatternRecord Pattern, bool Created)> RecordMatchAsync(
        string tenant, PatternRecord incoming, int? ticketId, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(incoming);
        var now = clock.GetUtcNow();
        lock (_gate) {
            var state = Tenant(tenant);
            var existing = state.Patterns.Values.FirstOrDefault(p =>
                p.Kind == incoming.Kind && p.Fingerprint == incoming.Fingerprint && p.ClientId == incoming.ClientId);
            if (existing is not null) {
                var updated = existing with {
                    MatchCount = existing.MatchCount + 1,
                    Guidance = string.IsNullOrWhiteSpace(incoming.Guidance) ? existing.Guidance : incoming.Guidance,
                    Tags = PatternIds.MergeTags(existing.Tags, incoming.Tags),
                    SampleTicketIds = PatternIds.AppendSampleTicket(existing.SampleTicketIds, ticketId),
                    UpdatedAt = now,
                    LastMatchedAt = now
                };
                state.Patterns[updated.Id] = updated;
                return Task.FromResult((updated, false));
            }

            var created = incoming with {
                Id = PatternIds.IsValid(incoming.Id) ? incoming.Id : PatternIds.NewId(),
                Tenant = tenant,
                MatchCount = Math.Max(1, incoming.MatchCount),
                SampleTicketIds = PatternIds.AppendSampleTicket(incoming.SampleTicketIds, ticketId),
                CreatedAt = now,
                UpdatedAt = now,
                LastMatchedAt = now
            };
            state.Patterns[created.Id] = created;
            return Task.FromResult((created, true));
        }
    }

    public Task<PatternRecord?> IncrementMatchAsync(
        string tenant, string id, int? ticketId, string? refinedGuidance, IReadOnlyList<string>? extraTags, CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        lock (_gate) {
            var state = Tenant(tenant);
            if (!state.Patterns.TryGetValue(id, out var existing)) {
                return Task.FromResult<PatternRecord?>(null);
            }
            var updated = existing with {
                MatchCount = existing.MatchCount + 1,
                Guidance = string.IsNullOrWhiteSpace(refinedGuidance) ? existing.Guidance : refinedGuidance.Trim(),
                Tags = PatternIds.MergeTags(existing.Tags, extraTags),
                SampleTicketIds = PatternIds.AppendSampleTicket(existing.SampleTicketIds, ticketId),
                UpdatedAt = now,
                LastMatchedAt = now
            };
            state.Patterns[id] = updated;
            return Task.FromResult<PatternRecord?>(updated);
        }
    }

    public Task<bool> DeleteAsync(string tenant, string id, CancellationToken cancellationToken) {
        lock (_gate) {
            return Task.FromResult(Tenant(tenant).Patterns.Remove(id));
        }
    }

    public Task<bool> TryRecordObservationAsync(string tenant, string kind, int ticketId, CancellationToken cancellationToken) {
        lock (_gate) {
            return Task.FromResult(Tenant(tenant).Observations.Add($"{kind}:{ticketId}"));
        }
    }

    public Task<HashSet<int>> GetObservedTicketIdsAsync(string tenant, string kind, IReadOnlyCollection<int> ticketIds, CancellationToken cancellationToken) {
        var found = new HashSet<int>();
        if (ticketIds.Count == 0) {
            return Task.FromResult(found);
        }
        lock (_gate) {
            var observations = Tenant(tenant).Observations;
            foreach (var id in ticketIds) {
                if (observations.Contains($"{kind}:{id}")) {
                    found.Add(id);
                }
            }
        }
        return Task.FromResult(found);
    }

    public Task<bool> TryRecordApplicationAsync(string tenant, string patternId, int ticketId, CancellationToken cancellationToken) {
        lock (_gate) {
            return Task.FromResult(Tenant(tenant).Applications.Add($"{patternId}:{ticketId}"));
        }
    }

    public Task<bool> TryConsumeDailyRunAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken) {
        lock (_gate) {
            var days = Tenant(tenant).DailyRuns;
            var used = days.GetValueOrDefault(day);
            if (used >= max) {
                return Task.FromResult(false);
            }
            days[day] = used + 1;
            return Task.FromResult(true);
        }
    }

    public void Dispose() { }

    private TenantData Tenant(string tenant) {
        if (!_tenants.TryGetValue(tenant, out var data)) {
            data = new TenantData();
            _tenants[tenant] = data;
        }
        return data;
    }

    private static bool MatchesText(PatternRecord p, string query) =>
        p.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        p.ProblemSummary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        p.Guidance.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        p.Fingerprint.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (p.Category1?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
        p.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static int LexicalHits(PatternRecord p, string[] tokens) =>
        CountTokenHits($"{p.Title} {p.ProblemSummary} {p.Category1} {p.Fingerprint} {string.Join(' ', p.Tags)}", tokens);

    private static int TitleHits(PatternRecord p, string[] tokens) =>
        CountTokenHits($"{p.Title} {p.Fingerprint} {string.Join(' ', p.Tags)}", tokens);

    private static int CountTokenHits(string text, string[] tokens) {
        if (tokens.Length == 0) {
            return 0;
        }
        var docTokens = PatternSearch.ExtractTokens(text, maxTokens: 256);
        if (docTokens.Length == 0) {
            return 0;
        }
        var set = new HashSet<string>(docTokens, StringComparer.Ordinal);
        return tokens.Count(tok => set.Contains(tok) || docTokens.Any(d => d.StartsWith(tok, StringComparison.Ordinal) || tok.StartsWith(d, StringComparison.Ordinal)));
    }

    private static int Score(PatternRecord p, PatternCandidateQuery query, int lexicalHits, int titleHits) {
        var score = (lexicalHits * 10) + (titleHits * 8);
        if (query.ClientId is { } cid && p.ClientId == cid) {
            score += 3;
        }
        if (!string.IsNullOrEmpty(query.Category1) && string.Equals(p.Category1, query.Category1, StringComparison.OrdinalIgnoreCase)) {
            score += 2;
        }
        if (query.TicketTypeId is { } tt && p.TicketTypeId == tt) {
            score += 1;
        }
        if (!string.IsNullOrEmpty(query.Team) && string.Equals(p.Team, query.Team, StringComparison.OrdinalIgnoreCase)) {
            score += 1;
        }
        return score;
    }
}
