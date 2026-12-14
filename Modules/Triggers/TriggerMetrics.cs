namespace HaloPsaMcp.Modules.Triggers;

internal sealed class TriggerMetrics {
    private long _matched;
    private long _enqueued;
    private long _dropped;
    private long _delivered;
    private long _failed;
    private long _retries;
    private long _cronTicks;

    public long Matched => Interlocked.Read(ref _matched);
    public long Enqueued => Interlocked.Read(ref _enqueued);
    public long Dropped => Interlocked.Read(ref _dropped);
    public long Delivered => Interlocked.Read(ref _delivered);
    public long Failed => Interlocked.Read(ref _failed);
    public long Retries => Interlocked.Read(ref _retries);
    public long CronTicks => Interlocked.Read(ref _cronTicks);

    internal void RecordMatched() => Interlocked.Increment(ref _matched);
    internal void RecordEnqueued() => Interlocked.Increment(ref _enqueued);
    internal void RecordDropped() => Interlocked.Increment(ref _dropped);
    internal void RecordDelivered() => Interlocked.Increment(ref _delivered);
    internal void RecordFailed() => Interlocked.Increment(ref _failed);
    internal void RecordRetry() => Interlocked.Increment(ref _retries);
    internal void RecordCronTick() => Interlocked.Increment(ref _cronTicks);

    internal IEnumerable<(string Name, long Value)> Counters() => [
        ("halopsa_mcp_triggers_matched_total", Matched),
        ("halopsa_mcp_triggers_enqueued_total", Enqueued),
        ("halopsa_mcp_triggers_dropped_total", Dropped),
        ("halopsa_mcp_triggers_delivered_total", Delivered),
        ("halopsa_mcp_triggers_failed_total", Failed),
        ("halopsa_mcp_triggers_retries_total", Retries),
        ("halopsa_mcp_triggers_cron_ticks_total", CronTicks)
    ];
}

/// <summary>Trigger router logs carry trigger names, ids and HTTP statuses only — never secrets, auth headers or ticket text.</summary>
internal static partial class TriggerLog {
    [LoggerMessage(EventId = 1800, Level = LogLevel.Information,
        Message = "Trigger router started | total={Total} eventTriggers={EventTriggers} cronTriggers={CronTriggers}")]
    public static partial void TriggerRouterStarted(this ILogger logger, int total, int eventTriggers, int cronTriggers);

    [LoggerMessage(EventId = 1801, Level = LogLevel.Information,
        Message = "Trigger delivered | trigger={Trigger} cloudEventId={CloudEventId} status={Status} attempt={Attempt}")]
    public static partial void TriggerDelivered(this ILogger logger, string trigger, string cloudEventId, int status, int attempt);

    [LoggerMessage(EventId = 1802, Level = LogLevel.Warning,
        Message = "Trigger delivery failed | trigger={Trigger} cloudEventId={CloudEventId} reason={Reason} attempt={Attempt}")]
    public static partial void TriggerDeliveryFailed(this ILogger logger, string trigger, string cloudEventId, string reason, int attempt);

    [LoggerMessage(EventId = 1803, Level = LogLevel.Warning,
        Message = "Trigger dispatch queue full — event dropped | trigger={Trigger} cloudEventId={CloudEventId}")]
    public static partial void TriggerDropped(this ILogger logger, string trigger, string cloudEventId);

    [LoggerMessage(EventId = 1804, Level = LogLevel.Warning,
        Message = "Trigger event routing failed | error={Error}")]
    public static partial void TriggerRoutingFailed(this ILogger logger, string error);

    [LoggerMessage(EventId = 1805, Level = LogLevel.Warning,
        Message = "Trigger ticket condition check failed | trigger={Trigger} ticket={TicketId} error={Error}")]
    public static partial void TriggerConditionCheckFailed(this ILogger logger, string trigger, int ticketId, string error);

    [LoggerMessage(EventId = 1806, Level = LogLevel.Warning,
        Message = "Trigger cron tick evaluation failed | error={Error}")]
    public static partial void TriggerCronTickFailed(this ILogger logger, string error);
}
