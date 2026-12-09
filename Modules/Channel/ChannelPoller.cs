namespace HaloPsaMcp.Modules.Channel;

internal interface IChannelEventSource {
    /// <summary>New inbox events received at or after <paramref name="since"/>, oldest first.</summary>
    Task<ChannelEventPage> ListNewAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken);
}

internal interface IChannelSink {
    Task SendAsync(ChannelNotification notification, CancellationToken cancellationToken);
}

internal sealed class ChannelPoller(
    ChannelOptions options,
    IChannelEventSource source,
    IChannelSink sink,
    ChannelCursorStore store,
    TimeProvider clock,
    ILogger<ChannelPoller> logger) {
    internal const int PageSize = 50;
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    // Covers modest clock skew between this machine and the server on the first run.
    internal static readonly TimeSpan FirstRunLookback = TimeSpan.FromMinutes(1);

    private ChannelCursor? _cursor;

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (delay, ct) => Task.Delay(delay, ct);

    internal ChannelCursor Cursor => _cursor ??= store.Load(options.ServerUrl, clock.GetUtcNow() - FirstRunLookback);

    internal static TimeSpan NextDelay(TimeSpan interval, int consecutiveFailures) {
        if (consecutiveFailures <= 0) {
            return interval;
        }
        var factor = Math.Pow(2, Math.Min(consecutiveFailures, 16));
        var backoff = TimeSpan.FromTicks((long)Math.Min(interval.Ticks * factor, MaxBackoff.Ticks));
        return backoff > interval ? backoff : interval;
    }

    internal bool Matches(ChannelEvent e) {
        var typeOk = options.RecordTypes.Count == 0 || options.RecordTypes.Contains(e.RecordType);
        var eventOk = options.Events.Count == 0 || (e.Event is { } name && options.Events.Contains(name.ToLowerInvariant()));
        var agentOk = options.AgentIds.Count == 0 || (e.AgentId is { } agent && options.AgentIds.Contains(agent));
        var recordOk = options.RecordIds.Count == 0 || MatchesRecord(e);
        return typeOk && eventOk && agentOk && recordOk;
    }

    private bool MatchesRecord(ChannelEvent e) =>
        (e.RecordId is { } id && options.RecordIds.Contains(id)) || e.RelatedTicketIds.Any(options.RecordIds.Contains);

    internal async Task<int> PollOnceAsync(CancellationToken cancellationToken) {
        var cursor = Cursor;
        var page = await source.ListNewAsync(cursor.Since, PageSize, cancellationToken).ConfigureAwait(false);
        var recent = cursor.RecentIds.ToHashSet(StringComparer.Ordinal);
        var unseen = page.Events.Where(e => !recent.Contains(e.Id)).ToList();

        var processed = new List<ChannelEvent>();
        var sent = 0;
        try {
            foreach (var e in unseen) {
                var matches = Matches(e);
                if (matches && sent == options.MaxPerPoll) {
                    break;
                }
                if (matches) {
                    await sink.SendAsync(ChannelNotifications.Build(e), cancellationToken).ConfigureAwait(false);
                    sent++;
                }
                processed.Add(e);
            }
        } finally {
            Commit(cursor, page, unseen, processed);
        }
        if (sent > 0 || processed.Count > 0) {
            logger.ChannelPolled(page.Events.Count, sent, processed.Count - sent);
        }
        return sent;
    }

    private void Commit(ChannelCursor cursor, ChannelEventPage page, List<ChannelEvent> unseen, List<ChannelEvent> processed) {
        ChannelCursor next;
        if (processed.Count > 0) {
            next = cursor.Advance(processed.Max(e => e.ReceivedAt), processed.Select(e => e.Id));
        } else if (unseen.Count == 0 && page.MoreAvailable && page.Events.Count > 0) {
            // A full page of already-sent events at one timestamp would otherwise stall the cursor forever.
            next = cursor.Advance(page.Events.Max(e => e.ReceivedAt).AddTicks(1), []);
        } else {
            return;
        }
        _cursor = next;
        store.Save(next);
    }

    internal async Task RunAsync(CancellationToken cancellationToken) {
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested) {
            try {
                await PollOnceAsync(cancellationToken).ConfigureAwait(false);
                failures = 0;
            } catch (ChannelSourceException ex) {
                failures++;
                logger.ChannelPollFailed(failures, ex.Message);
            } catch (IOException ex) {
                failures++;
                logger.ChannelPollFailed(failures, $"could not save the cursor to {store.Path}: {ex.Message}");
            } catch (UnauthorizedAccessException ex) {
                failures++;
                logger.ChannelPollFailed(failures, $"could not save the cursor to {store.Path}: {ex.Message}");
            }
            try {
                await Delay(NextDelay(options.PollInterval, failures), cancellationToken).ConfigureAwait(false);
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                return;
            }
        }
    }
}

internal static partial class ChannelLog {
    [LoggerMessage(EventId = 1700, Level = LogLevel.Information, Message = "Channel poll | listed={Listed} sent={Sent} filtered={Filtered}")]
    public static partial void ChannelPolled(this ILogger logger, int listed, int sent, int filtered);

    [LoggerMessage(EventId = 1701, Level = LogLevel.Warning, Message = "Channel poll failed; backing off | failures={Failures} error={Error}")]
    public static partial void ChannelPollFailed(this ILogger logger, int failures, string error);

    [LoggerMessage(EventId = 1702, Level = LogLevel.Information, Message = "Channel sign-in needed; open {Url}")]
    public static partial void ChannelSignInNeeded(this ILogger logger, Uri url);

    [LoggerMessage(EventId = 1703, Level = LogLevel.Information, Message = "Channel ready | server={Server} interval={Interval}s maxPerPoll={MaxPerPoll}")]
    public static partial void ChannelReady(this ILogger logger, Uri server, double interval, int maxPerPoll);
}
