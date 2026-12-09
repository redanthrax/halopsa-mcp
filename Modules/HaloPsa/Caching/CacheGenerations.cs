using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;
using StackExchange.Redis;

namespace HaloPsaMcp.Modules.HaloPsa.Caching;

/// <summary>
/// Per-tag generation stamps. Entry keys include the current stamps of their tags, so bumping a
/// tag makes every entry carrying it unreachable on every replica at once. HybridCache's own tag
/// invalidation is not used: each process reads a tag's invalidation time from L2 only once, so
/// later invalidations from other replicas would go unseen.
/// </summary>
internal interface ICacheGenerations {
    /// <summary>Current stamps in <paramref name="tagKeys"/> order, or null when they can't be read.</summary>
    Task<string[]?> GetAsync(IReadOnlyList<string> tagKeys, CancellationToken cancellationToken);

    Task<bool> BumpAsync(IReadOnlyList<string> tagKeys, CancellationToken cancellationToken);
}

internal static class CacheGeneration {
    internal const string Initial = "0";

    // Must outlive every cache entry: once a stamp expires its tag reverts to Initial, which is safe
    // only if no entry created under the old Initial stamp can still be alive.
    internal static TimeSpan Lifetime(HaloPsaCacheOptions options) {
        var longest = options.Ttls.Values.DefaultIfEmpty(TimeSpan.Zero).Max();
        var lifetime = longest + TimeSpan.FromMinutes(1);
        return lifetime > TimeSpan.FromHours(24) ? lifetime : TimeSpan.FromHours(24);
    }

    internal static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
}

internal sealed class MemoryCacheGenerations(TimeSpan lifetime) : ICacheGenerations, IDisposable {
    private readonly MemoryCache _stamps = new(new MemoryCacheOptions());

    public Task<string[]?> GetAsync(IReadOnlyList<string> tagKeys, CancellationToken cancellationToken) {
        var stamps = new string[tagKeys.Count];
        for (var i = 0; i < tagKeys.Count; i++) {
            stamps[i] = _stamps.TryGetValue(tagKeys[i], out string? stamp) && stamp is not null
                ? stamp
                : CacheGeneration.Initial;
        }
        return Task.FromResult<string[]?>(stamps);
    }

    public Task<bool> BumpAsync(IReadOnlyList<string> tagKeys, CancellationToken cancellationToken) {
        foreach (var key in tagKeys) {
            _stamps.Set(key, CacheGeneration.NewStamp(), lifetime);
        }
        return Task.FromResult(true);
    }

    public void Dispose() => _stamps.Dispose();
}

internal sealed class RedisCacheGenerations(
    IConnectionMultiplexer redis, TimeSpan lifetime, ILogger logger) : ICacheGenerations {
    internal const string KeyPrefix = "halopsa:cache:g:";

    public async Task<string[]?> GetAsync(IReadOnlyList<string> tagKeys, CancellationToken cancellationToken) {
        try {
            var values = await redis.GetDatabase()
                .StringGetAsync(tagKeys.Select(k => (RedisKey)(KeyPrefix + k)).ToArray())
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            return values.Select(v => v.IsNullOrEmpty ? CacheGeneration.Initial : v.ToString()).ToArray();
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.CacheGenerationReadFailed(ex.GetType().Name);
            return null;
        }
    }

    public async Task<bool> BumpAsync(IReadOnlyList<string> tagKeys, CancellationToken cancellationToken) {
        try {
            var db = redis.GetDatabase();
            await Task.WhenAll(tagKeys.Select(k =>
                    db.StringSetAsync(KeyPrefix + k, CacheGeneration.NewStamp(), lifetime)))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            logger.CacheInvalidationFailed(ex.GetType().Name);
            return false;
        }
    }
}
