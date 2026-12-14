using System.Collections.Concurrent;
using StackExchange.Redis;

namespace HaloPsaMcp.Modules.Triggers;

/// <summary>
/// Atomic deduplication store for scheduled cron ticks and webhook trigger deliveries so
/// multi-replica deployments never double-fire the same tick or delivery.
/// </summary>
internal interface ITriggerDedupeStore {
    Task<bool> TryClaimAsync(string tenant, string triggerName, string dedupeKey, TimeSpan ttl, CancellationToken cancellationToken);
}

internal sealed class RedisTriggerDedupeStore(IConnectionMultiplexer redis) : ITriggerDedupeStore {
    private const string KeyPrefix = "halopsa:triggers:dedupe:";

    public Task<bool> TryClaimAsync(string tenant, string triggerName, string dedupeKey, TimeSpan ttl, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (RedisKey)$"{KeyPrefix}{tenant}:{triggerName}:{dedupeKey}";
        return redis.GetDatabase().StringSetAsync(key, "1", ttl, When.NotExists);
    }
}

internal sealed class MemoryTriggerDedupeStore(TimeProvider clock) : ITriggerDedupeStore {
    internal const int MaxEntries = 10_000;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);

    public Task<bool> TryClaimAsync(string tenant, string triggerName, string dedupeKey, TimeSpan ttl, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        var key = $"{tenant}:{triggerName}:{dedupeKey}";

        if (_seen.Count >= MaxEntries) {
            Prune(now);
        }

        while (true) {
            if (_seen.TryGetValue(key, out var existing)) {
                if (existing > now) {
                    return Task.FromResult(false);
                }
                if (_seen.TryUpdate(key, now + ttl, existing)) {
                    return Task.FromResult(true);
                }
                continue;
            }
            if (_seen.TryAdd(key, now + ttl)) {
                return Task.FromResult(true);
            }
        }
    }

    private void Prune(DateTimeOffset now) {
        foreach (var entry in _seen.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) {
            _seen.TryRemove(entry, out _);
        }
        if (_seen.Count >= MaxEntries) {
            foreach (var entry in _seen.OrderBy(kv => kv.Value).Take(_seen.Count - MaxEntries / 2).Select(kv => kv.Key).ToList()) {
                _seen.TryRemove(entry, out _);
            }
        }
    }
}
