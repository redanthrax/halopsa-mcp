namespace HaloPsaMcp.Modules.HaloPsa.Events;

internal sealed class EventInboxMetrics {
    private long _received;
    private long _deduped;
    private long _trimmed;
    private long _failed;

    public long Received => Interlocked.Read(ref _received);
    public long Deduped => Interlocked.Read(ref _deduped);
    public long Trimmed => Interlocked.Read(ref _trimmed);
    public long Failed => Interlocked.Read(ref _failed);

    internal void Record(EventAppendResult result) {
        Interlocked.Add(ref _received, result.Added);
        Interlocked.Add(ref _deduped, result.Deduped);
        Interlocked.Add(ref _trimmed, result.Trimmed);
    }

    internal void Failure() => Interlocked.Increment(ref _failed);
}

internal static partial class EventInboxLog {
    [LoggerMessage(EventId = 1600, Level = LogLevel.Information, Message = "HaloPSA event inbox | added={Added} deduped={Deduped} trimmed={Trimmed}")]
    public static partial void EventsAppended(this ILogger logger, int added, int deduped, int trimmed);

    [LoggerMessage(EventId = 1601, Level = LogLevel.Warning, Message = "HaloPSA event inbox append failed; cache eviction already ran | error={Error}")]
    public static partial void EventAppendFailed(this ILogger logger, string error);

    [LoggerMessage(EventId = 1602, Level = LogLevel.Information, Message = "HaloPSA event {Operation} | id={Id} user={User} outcome={Outcome}")]
    public static partial void EventChanged(this ILogger logger, string operation, string id, string user, string outcome);
}
