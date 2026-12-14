using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Events;

namespace HaloPsaMcp.Modules.Triggers;

/// <summary>
/// Routes HaloPSA webhook deliveries to matching outbound CloudEvents triggers.
/// Always fail-open so a trigger failure never rejects or retries a HaloPSA webhook delivery.
/// </summary>
internal sealed class TriggerEventRouter(
    AppConfig appConfig,
    TriggerOptions options,
    TriggerDispatcher dispatcher,
    ITriggerDedupeStore dedupeStore,
    TriggerTicketReader ticketReader,
    TriggerMetrics metrics,
    TimeProvider clock,
    ILogger<TriggerEventRouter> logger) {
    private static readonly TimeSpan DeliveryDedupeTtl = TimeSpan.FromHours(2);

    internal async Task<int> RouteAsync(string tenant, IReadOnlyList<InboxDelivery> deliveries, CancellationToken cancellationToken) {
        if (!options.HasEnabledEvents || deliveries.Count == 0) {
            return 0;
        }
        try {
            var enabled = options.Triggers.Where(t => t.Enabled && t.Kind == TriggerKind.Event).ToList();
            var ticketCache = new Dictionary<int, JsonElement?>();
            var matched = 0;

            foreach (var delivery in deliveries) {
                var candidates = enabled.Where(t => MatchesDelivery(t, delivery)).ToList();
                foreach (var trigger in candidates) {
                    if (trigger.Conditions.HasAny) {
                        if (delivery.RecordType != "ticket" || delivery.RecordId is not { } ticketId || ticketId <= 0) {
                            continue;
                        }
                        var ticket = await GetTicketCachedAsync(ticketId, trigger.Name, ticketCache, cancellationToken).ConfigureAwait(false);
                        if (ticket is not { } fresh || !trigger.Conditions.Matches(fresh)) {
                            continue;
                        }
                    }

                    var claimed = await dedupeStore.TryClaimAsync(
                        tenant, trigger.Name, "evt:" + delivery.DedupeKey, DeliveryDedupeTtl, cancellationToken)
                        .ConfigureAwait(false);
                    if (!claimed) {
                        continue;
                    }

                    var (cloudEventId, jsonBody) = TriggerCloudEvent.BuildForEvent(
                        appConfig, tenant, trigger, delivery, clock.GetUtcNow());
                    metrics.RecordMatched();
                    dispatcher.Enqueue(new TriggerDispatchJob(trigger, cloudEventId, jsonBody));
                    matched++;
                }
            }
            return matched;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.TriggerRoutingFailed(ex.GetType().Name);
            return 0;
        }
    }

    private async Task<JsonElement?> GetTicketCachedAsync(
        int ticketId, string triggerName, Dictionary<int, JsonElement?> cache, CancellationToken cancellationToken) {
        if (cache.TryGetValue(ticketId, out var existing)) {
            return existing;
        }
        try {
            var ticket = await ticketReader.GetTicketAsync(ticketId, cancellationToken).ConfigureAwait(false);
            cache[ticketId] = ticket;
            return ticket;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.TriggerConditionCheckFailed(triggerName, ticketId, ex.GetType().Name);
            cache[ticketId] = null;
            return null;
        }
    }

    private static bool MatchesDelivery(TriggerDefinition trigger, InboxDelivery delivery) {
        if (trigger.RecordTypes is { } types && !types.Contains(delivery.RecordType)) {
            return false;
        }
        if (trigger.Events is { } events && (delivery.EventNumber is not { } num || !events.Contains(num))) {
            return false;
        }
        return true;
    }
}
