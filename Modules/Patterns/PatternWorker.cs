using System.Threading.Channels;
using HaloPsaMcp.Modules.HaloPsa.Events;

namespace HaloPsaMcp.Modules.Patterns;

internal sealed record PatternWorkItem(int TicketId, int EventNumber, int? AgentId);

/// <summary>
/// Fail-open webhook bridge that queues ticket events into <see cref="PatternWorker"/>
/// without blocking or failing HaloPSA webhook deliveries.
/// </summary>
internal sealed class PatternEventRouter(PatternOptions options, PatternWorker? worker) {
    internal int EnqueueDeliveries(IReadOnlyList<InboxDelivery> deliveries) {
        if (!options.Enabled || worker is null || deliveries.Count == 0) {
            return 0;
        }
        var enqueued = 0;
        var relevantEvents = options.Kinds
            .Where(k => k.Enabled)
            .SelectMany(k => k.LearnEvents.Concat(k.MatchEvents))
            .ToHashSet();
        relevantEvents.Add(PatternOptions.DefaultMatchEvent);

        foreach (var d in deliveries.Where(d =>
                     d.RecordType == "ticket" &&
                     d.RecordId is > 0 &&
                     d.EventNumber is { } num &&
                     relevantEvents.Contains(num))) {
            if (worker.Enqueue(new PatternWorkItem(d.RecordId!.Value, d.EventNumber!.Value, d.AgentId))) {
                enqueued++;
            }
        }
        return enqueued;
    }
}

/// <summary>
/// Background worker draining ticket events to learn recurring patterns (e.g. on Closed tickets)
/// and match/apply proven patterns (e.g. on New Tickets).
/// </summary>
internal sealed class PatternWorker : BackgroundService {
    private const int QueueCapacity = 512;

    private readonly IPatternStore _store;
    private readonly PatternHalo _halo;
    private readonly PatternLearner _learner;
    private readonly PatternMatcher _matcher;
    private readonly PatternOptions _options;
    private readonly PatternMetrics _metrics;
    private readonly ILogger<PatternWorker> _logger;
    private readonly Channel<PatternWorkItem> _channel;

    public PatternWorker(
        IPatternStore store,
        PatternHalo halo,
        PatternLearner learner,
        PatternMatcher matcher,
        PatternOptions options,
        PatternMetrics metrics,
        ILogger<PatternWorker> logger) {
        _store = store;
        _halo = halo;
        _learner = learner;
        _matcher = matcher;
        _options = options;
        _metrics = metrics;
        _logger = logger;
        _channel = System.Threading.Channels.Channel.CreateBounded<PatternWorkItem>(new BoundedChannelOptions(QueueCapacity) {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = false,
            SingleWriter = false
        });
    }

    internal bool Enqueue(PatternWorkItem item) {
        if (_channel.Writer.TryWrite(item)) {
            return true;
        }
        _logger.PatternQueueDropped(item.TicketId);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!_options.Enabled) {
            return;
        }
        try {
            await _store.EnsureSchemaAsync(stoppingToken).ConfigureAwait(false);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.PatternSchemaInitFailed(ex.GetType().Name);
        }

        _logger.PatternWorkerStarted(
            _store.Backend,
            _options.Kinds.Count(k => k.Enabled),
            _options.Provider,
            _options.Model,
            _options.DefaultMinCountThreshold);

        var workers = Enumerable.Range(0, Math.Clamp(_options.Concurrency, 1, 16))
            .Select(_ => WorkerLoopAsync(stoppingToken))
            .ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private async Task WorkerLoopAsync(CancellationToken stoppingToken) {
        try {
            await foreach (var item in _channel.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false)) {
                await ProcessItemAsync(item, stoppingToken).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // Shutting down cleanly.
        }
    }

    internal async Task ProcessItemAsync(PatternWorkItem item, CancellationToken cancellationToken) {
        var serviceAgent = await _halo.ServiceAgentIdAsync(cancellationToken).ConfigureAwait(false);
        if (serviceAgent is not null && item.AgentId == serviceAgent) {
            return;
        }

        var enabledKinds = _options.Kinds.Where(k => k.Enabled).ToList();
        var learnKinds = enabledKinds.Where(k => k.LearnEvents.Contains(item.EventNumber)).ToList();
        var matchKinds = enabledKinds.Where(k => k.MatchEvents.Contains(item.EventNumber)).ToList();
        if (item.EventNumber == PatternOptions.DefaultMatchEvent) {
            var configuredNames = _options.Kinds
                .Select(k => k.Name)
                .ToHashSet(StringComparer.Ordinal);
            var storedKinds = await _store.ListActiveKindsAsync(
                _halo.Tenant, readyOnly: true, _options.DefaultMinCountThreshold, cancellationToken)
                .ConfigureAwait(false);
            foreach (var customKind in storedKinds) {
                if (!configuredNames.Contains(customKind)) {
                    matchKinds.Add(PatternOptions.BuildCustomMatchKind(customKind));
                }
            }
        }
        if (learnKinds.Count == 0 && matchKinds.Count == 0) {
            return;
        }

        var ticket = await _halo.GetTicketAsync(item.TicketId, cancellationToken).ConfigureAwait(false);
        if (ticket is not { } freshTicket) {
            return;
        }

        foreach (var kind in learnKinds) {
            try {
                await _learner.LearnFromTicketElementAsync(freshTicket, kind, force: false, cancellationToken).ConfigureAwait(false);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                _metrics.RecordFailed();
                _logger.PatternProcessingFailed(item.TicketId, kind.Name, "learn", ex.GetType().Name);
            }
        }

        foreach (var kind in matchKinds) {
            if (kind.Conditions.HasAny && !kind.Conditions.Matches(freshTicket)) {
                continue;
            }
            try {
                var matched = await _matcher.MatchTicketAsync(freshTicket, kind, includeLearning: false, cancellationToken).ConfigureAwait(false);
                if (matched is not null) {
                    await _matcher.ApplyMatchAsync(freshTicket, kind, matched, cancellationToken).ConfigureAwait(false);
                }
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                _metrics.RecordFailed();
                _logger.PatternProcessingFailed(item.TicketId, kind.Name, "match", ex.GetType().Name);
            }
        }
    }
}
