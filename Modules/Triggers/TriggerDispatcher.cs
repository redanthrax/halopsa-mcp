using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using HaloPsaMcp.Modules.Common.Security;

namespace HaloPsaMcp.Modules.Triggers;

internal sealed record TriggerDispatchJob(TriggerDefinition Trigger, string CloudEventId, string JsonBody);

internal sealed record TriggerDeliveryResult(bool Delivered, int? StatusCode, int Attempts, string? Error);

/// <summary>
/// Dispatches signed CloudEvents 1.0 webhooks asynchronously via a bounded channel with
/// bounded exponential retries on transient errors (408, 429, 5xx, network/timeout).
/// </summary>
internal sealed class TriggerDispatcher : BackgroundService {
    internal const string HttpClientName = "triggers";
    internal const int QueueCapacity = 512;
    private const int MaxConcurrency = 4;

    private static readonly TimeSpan[] RetryDelays = [
        TimeSpan.FromMilliseconds(250),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(15)
    ];

    private readonly TriggerOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TriggerMetrics _metrics;
    private readonly TimeProvider _clock;
    private readonly ILogger<TriggerDispatcher> _logger;
    private readonly Channel<TriggerDispatchJob> _channel;

    public TriggerDispatcher(
        TriggerOptions options,
        IHttpClientFactory httpClientFactory,
        TriggerMetrics metrics,
        TimeProvider clock,
        ILogger<TriggerDispatcher> logger) {
        _options = options;
        _httpClientFactory = httpClientFactory;
        _metrics = metrics;
        _clock = clock;
        _logger = logger;
        _channel = System.Threading.Channels.Channel.CreateBounded<TriggerDispatchJob>(new BoundedChannelOptions(QueueCapacity) {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = false,
            SingleWriter = false
        });
    }

    internal bool Enqueue(TriggerDispatchJob job) {
        ArgumentNullException.ThrowIfNull(job);
        if (_channel.Writer.TryWrite(job)) {
            _metrics.RecordEnqueued();
            return true;
        }
        _metrics.RecordDropped();
        _logger.TriggerDropped(job.Trigger.Name, job.CloudEventId);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!_options.Enabled) {
            return;
        }
        _logger.TriggerRouterStarted(
            _options.Triggers.Count(t => t.Enabled),
            _options.Triggers.Count(t => t.Enabled && t.Kind == TriggerKind.Event),
            _options.Triggers.Count(t => t.Enabled && t.Kind == TriggerKind.Schedule));

        var workers = Enumerable.Range(0, MaxConcurrency)
            .Select(_ => WorkerLoopAsync(stoppingToken))
            .ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    private async Task WorkerLoopAsync(CancellationToken stoppingToken) {
        try {
            await foreach (var job in _channel.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false)) {
                await DeliverAsync(job, stoppingToken).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // Shutting down cleanly.
        }
    }

    internal async Task<TriggerDeliveryResult> DeliverAsync(TriggerDispatchJob job, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(job);
        var maxAttempts = 1 + Math.Clamp(_options.MaxRetries, 0, RetryDelays.Length);
        int? lastStatus = null;
        string? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++) {
            var (delivered, status, retryable, error) = await SendOnceAsync(job, cancellationToken).ConfigureAwait(false);
            lastStatus = status;
            lastError = error;

            if (delivered) {
                _metrics.RecordDelivered();
                _logger.TriggerDelivered(job.Trigger.Name, job.CloudEventId, status ?? 200, attempt);
                return new TriggerDeliveryResult(true, status, attempt, null);
            }

            _logger.TriggerDeliveryFailed(job.Trigger.Name, job.CloudEventId, error ?? $"HTTP {status}", attempt);
            if (!retryable || attempt == maxAttempts) {
                _metrics.RecordFailed();
                return new TriggerDeliveryResult(false, status, attempt, error);
            }

            _metrics.RecordRetry();
            var delay = RetryDelays[Math.Min(attempt - 1, RetryDelays.Length - 1)];
            await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
        }

        _metrics.RecordFailed();
        return new TriggerDeliveryResult(false, lastStatus, maxAttempts, lastError);
    }

    private async Task<(bool Delivered, int? Status, bool Retryable, string? Error)> SendOnceAsync(
        TriggerDispatchJob job, CancellationToken cancellationToken) {
        using var request = BuildRequest(job);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.RequestTimeout);
        try {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode) {
                return (true, status, false, null);
            }
            var retryable = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                || status >= 500;
            return (false, status, retryable, $"HTTP {status}");
        } catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested) {
            return (false, null, true, "timeout");
        } catch (HttpRequestException ex) {
            return (false, null, true, ex.GetType().Name);
        }
    }

    private HttpRequestMessage BuildRequest(TriggerDispatchJob job) {
        var request = new HttpRequestMessage(HttpMethod.Post, job.Trigger.TargetUrl) {
            Content = new StringContent(job.JsonBody, Encoding.UTF8, TriggerCloudEvent.ContentType)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation(TriggerCloudEvent.TriggerHeader, job.Trigger.Name);

        if (job.Trigger.SigningSecretEnv is { } secretEnv && SecretEnv.Get(secretEnv) is { Length: > 0 } secret) {
            var (ts, sig) = TriggerCloudEvent.Sign(secret, job.JsonBody, _clock.GetUtcNow());
            request.Headers.TryAddWithoutValidation(TriggerCloudEvent.TimestampHeader, ts);
            request.Headers.TryAddWithoutValidation(TriggerCloudEvent.SignatureHeader, sig);
        }

        if (job.Trigger.AuthHeaderEnv is { } authEnv && SecretEnv.Get(authEnv) is { Length: > 0 } authHeader) {
            request.Headers.TryAddWithoutValidation("Authorization", authHeader);
        }

        return request;
    }
}
