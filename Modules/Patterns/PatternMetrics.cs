namespace HaloPsaMcp.Modules.Patterns;

internal sealed class PatternMetrics {
    private long _learned;
    private long _incremented;
    private long _matched;
    private long _applied;
    private long _skipped;
    private long _failed;
    private long _capped;

    public long Learned => Interlocked.Read(ref _learned);
    public long Incremented => Interlocked.Read(ref _incremented);
    public long Matched => Interlocked.Read(ref _matched);
    public long Applied => Interlocked.Read(ref _applied);
    public long Skipped => Interlocked.Read(ref _skipped);
    public long Failed => Interlocked.Read(ref _failed);
    public long Capped => Interlocked.Read(ref _capped);

    internal void RecordLearned() => Interlocked.Increment(ref _learned);
    internal void RecordIncremented() => Interlocked.Increment(ref _incremented);
    internal void RecordMatched() => Interlocked.Increment(ref _matched);
    internal void RecordApplied() => Interlocked.Increment(ref _applied);
    internal void RecordSkipped() => Interlocked.Increment(ref _skipped);
    internal void RecordFailed() => Interlocked.Increment(ref _failed);
    internal void RecordCapped() => Interlocked.Increment(ref _capped);

    internal IEnumerable<(string Name, long Value)> Counters() => [
        ("halopsa_mcp_playbooks_learned_total", Learned),
        ("halopsa_mcp_playbooks_incremented_total", Incremented),
        ("halopsa_mcp_playbooks_matched_total", Matched),
        ("halopsa_mcp_playbooks_applied_total", Applied),
        ("halopsa_mcp_playbooks_skipped_total", Skipped),
        ("halopsa_mcp_playbooks_failed_total", Failed),
        ("halopsa_mcp_playbooks_capped_total", Capped)
    ];
}

/// <summary>Pattern engine logs carry IDs, kinds, counts and action modes only — never ticket content or secrets.</summary>
internal static partial class PatternLog {
    [LoggerMessage(EventId = 1900, Level = LogLevel.Information,
        Message = "Pattern learning worker started | backend={Backend} kinds={Kinds} provider={Provider} model={Model} minCount={MinCount}")]
    public static partial void PatternWorkerStarted(this ILogger logger, string backend, int kinds, string provider, string model, int minCount);

    [LoggerMessage(EventId = 1901, Level = LogLevel.Information,
        Message = "Pattern learned | id={PatternId} kind={Kind} ticket={TicketId} created={Created} matchCount={MatchCount}")]
    public static partial void PatternLearned(this ILogger logger, string patternId, string kind, int ticketId, bool created, int matchCount);

    [LoggerMessage(EventId = 1902, Level = LogLevel.Information,
        Message = "Pattern applied | id={PatternId} kind={Kind} ticket={TicketId} action={ActionMode} matchCount={MatchCount}")]
    public static partial void PatternApplied(this ILogger logger, string patternId, string kind, int ticketId, string actionMode, int matchCount);

    [LoggerMessage(EventId = 1903, Level = LogLevel.Warning,
        Message = "Pattern processing failed | ticket={TicketId} kind={Kind} stage={Stage} error={Error}")]
    public static partial void PatternProcessingFailed(this ILogger logger, int ticketId, string kind, string stage, string error);

    [LoggerMessage(EventId = 1904, Level = LogLevel.Warning,
        Message = "Pattern daily run cap reached | ticket={TicketId} cap={Cap}")]
    public static partial void PatternDailyCapReached(this ILogger logger, int ticketId, int cap);

    [LoggerMessage(EventId = 1905, Level = LogLevel.Warning,
        Message = "Pattern queue full — ticket event dropped | ticket={TicketId}")]
    public static partial void PatternQueueDropped(this ILogger logger, int ticketId);

    [LoggerMessage(EventId = 1906, Level = LogLevel.Warning,
        Message = "Pattern PostgreSQL schema initialization failed | error={Error}")]
    public static partial void PatternSchemaInitFailed(this ILogger logger, string error);
}
