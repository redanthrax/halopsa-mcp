namespace HaloPsaMcp.Modules.Patterns;

/// <summary>
/// Persistent store for AI-categorized ticket patterns, occurrence counts, and observation/application dedupe markers.
/// Implemented by <see cref="PostgresPatternStore"/> in production and <see cref="MemoryPatternStore"/> in unit tests.
/// </summary>
internal interface IPatternStore : IDisposable {
    string Backend { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken);

    Task<bool> CheckHealthAsync(CancellationToken cancellationToken);

    Task<PatternRecord?> GetAsync(string tenant, string id, CancellationToken cancellationToken);

    Task<IReadOnlyList<PatternRecord>> ListAsync(string tenant, PatternQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ListActiveKindsAsync(string tenant, bool readyOnly, int defaultMinCount, CancellationToken cancellationToken);

    Task<IReadOnlyList<PatternRecord>> SearchCandidatesAsync(string tenant, PatternCandidateQuery query, CancellationToken cancellationToken);

    Task<PatternRecord> UpsertAsync(string tenant, PatternRecord pattern, CancellationToken cancellationToken);

    Task<(PatternRecord Pattern, bool Created)> RecordMatchAsync(
        string tenant, PatternRecord incoming, int? ticketId, CancellationToken cancellationToken);

    Task<PatternRecord?> IncrementMatchAsync(
        string tenant, string id, int? ticketId, string? refinedGuidance, IReadOnlyList<string>? extraTags, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(string tenant, string id, CancellationToken cancellationToken);

    Task<bool> TryRecordObservationAsync(string tenant, string kind, int ticketId, CancellationToken cancellationToken);

    Task<HashSet<int>> GetObservedTicketIdsAsync(string tenant, string kind, IReadOnlyCollection<int> ticketIds, CancellationToken cancellationToken);

    Task<bool> TryRecordApplicationAsync(string tenant, string patternId, int ticketId, CancellationToken cancellationToken);

    Task<bool> TryConsumeDailyRunAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken);
}
