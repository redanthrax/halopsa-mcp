using System.Globalization;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Models;

namespace HaloPsaMcp.Modules.Triggers;

/// <summary>
/// In-server 5-field cron scheduler that evaluates scheduled triggers on each minute boundary,
/// atomically deduplicates ticks across replicas via <see cref="ITriggerDedupeStore"/>, and
/// dispatches signed CloudEvents webhooks via <see cref="TriggerDispatcher"/>.
/// </summary>
internal sealed class TriggerSchedulerService(
    AppConfig appConfig,
    HaloPsaConfig haloConfig,
    TriggerOptions options,
    ITriggerDedupeStore dedupeStore,
    TriggerDispatcher dispatcher,
    TriggerMetrics metrics,
    TimeProvider clock,
    ILogger<TriggerSchedulerService> logger) : BackgroundService {
    private static readonly TimeSpan TickDedupeTtl = TimeSpan.FromHours(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!options.HasEnabledSchedules) {
            return;
        }

        while (!stoppingToken.IsCancellationRequested) {
            var now = clock.GetUtcNow();
            var nextMinute = TruncateToMinute(now).AddMinutes(1);
            var delay = nextMinute - now;
            if (delay > TimeSpan.Zero) {
                try {
                    await Task.Delay(delay, clock, stoppingToken).ConfigureAwait(false);
                } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                    return;
                }
            }

            try {
                await EvaluateTickAsync(clock.GetUtcNow(), stoppingToken).ConfigureAwait(false);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.TriggerCronTickFailed(ex.GetType().Name);
            }
        }
    }

    internal async Task<int> EvaluateTickAsync(DateTimeOffset utcNow, CancellationToken cancellationToken) {
        if (!options.HasEnabledSchedules) {
            return 0;
        }
        var minuteUtc = TruncateToMinute(utcNow);
        var tickKey = "cron:" + minuteUtc.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
        var tenant = HaloPsaReadCache.TenantKey(haloConfig);
        var fired = 0;

        foreach (var trigger in options.Triggers.Where(t => t.Enabled && t.Kind == TriggerKind.Schedule && t.ParsedSchedule is not null)) {
            var localTime = TimeZoneInfo.ConvertTime(minuteUtc, trigger.ResolvedTimeZone).DateTime;
            if (!trigger.ParsedSchedule!.Matches(localTime)) {
                continue;
            }
            var claimed = await dedupeStore.TryClaimAsync(tenant, trigger.Name, tickKey, TickDedupeTtl, cancellationToken)
                .ConfigureAwait(false);
            if (!claimed) {
                continue;
            }
            var (cloudEventId, jsonBody) = TriggerCloudEvent.BuildForSchedule(appConfig, tenant, trigger, minuteUtc);
            metrics.RecordMatched();
            metrics.RecordCronTick();
            dispatcher.Enqueue(new TriggerDispatchJob(trigger, cloudEventId, jsonBody));
            fired++;
        }

        return fired;
    }

    private static DateTimeOffset TruncateToMinute(DateTimeOffset value) =>
        new(value.UtcDateTime.Year, value.UtcDateTime.Month, value.UtcDateTime.Day,
            value.UtcDateTime.Hour, value.UtcDateTime.Minute, 0, TimeSpan.Zero);
}
