using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using StackExchange.Redis;
using HaloPsaMcp.Modules.HaloPsa.Models;

namespace HaloPsaMcp.Modules.HaloPsa.Caching;

/// <summary>
/// Caches HaloPSA read responses per tenant and per MCP session, in process (L1) and
/// optionally in Redis (L2). Writes invalidate by tag.
/// </summary>
public sealed class HaloPsaReadCache : IDisposable {
    private readonly HaloPsaCacheOptions _options;
    private readonly TimeProvider _clock;
    private readonly ServiceProvider? _services;
    private readonly HybridCache? _hybrid;
    private readonly ICacheGenerations? _generations;
    private readonly MemoryCacheGenerations? _memoryGenerations;
    private readonly Dictionary<TimeSpan, HybridCacheEntryOptions> _entryOptions;

    internal HaloPsaReadCache(
        HaloPsaCacheOptions options,
        ILoggerFactory loggerFactory,
        IConnectionMultiplexer? redis = null,
        IDataProtectionProvider? dataProtection = null,
        TimeProvider? clock = null) {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _entryOptions = options.Ttls.Values.Append(options.WebhookTtl).Distinct().ToDictionary(ttl => ttl, ttl => new HybridCacheEntryOptions {
            Expiration = ttl,
            LocalCacheExpiration = ttl
        });

        if (!options.IsEnabled) {
            return;
        }

        var logger = loggerFactory.CreateLogger<HaloPsaReadCache>();
        var lifetime = CacheGeneration.Lifetime(options);
        var services = new ServiceCollection();
        services.AddSingleton(_clock);
        services.AddSingleton<IMemoryCache>(_ => new MemoryCache(new MemoryCacheOptions { SizeLimit = options.MemoryLimitBytes }));
        if (options.Mode == HaloPsaCacheMode.Redis) {
            if (redis is null || dataProtection is null) {
                throw new InvalidOperationException("HALOPSA_CACHE=redis requires a Redis connection and DataProtection.");
            }
            services.AddSingleton<IDistributedCache>(new EncryptedRedisDistributedCache(redis, dataProtection, _clock, logger));
            _generations = new RedisCacheGenerations(redis, lifetime, logger);
        } else {
            _memoryGenerations = new MemoryCacheGenerations(lifetime);
            _generations = _memoryGenerations;
        }
        services.AddHybridCache(o => {
            o.MaximumPayloadBytes = options.MaxEntryBytes;
            o.MaximumKeyLength = 256;
        }).AddSerializerFactory(new CachedReadSerializerFactory());

        _services = services.BuildServiceProvider();
        _hybrid = _services.GetRequiredService<HybridCache>();
        logger.CacheConfigured(
            options.Mode.ToString().ToLowerInvariant(),
            string.Join(',', options.Tiers.Order().Select(t => t.ToString().ToLowerInvariant())),
            WebhookReads(options),
            options.MaxEntryBytes,
            options.MemoryLimitBytes);
    }

    internal HaloPsaCacheMetrics Metrics { get; } = new();

    internal bool IsActive => _hybrid is not null;

    internal async Task<T> GetOrFetchAsync<T>(
        string tenant,
        string? sessionId,
        HaloPsaCacheTier tier,
        string operation,
        string keyMaterial,
        IReadOnlyCollection<string> tags,
        Func<CancellationToken, Task<T>> fetch,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(tags);
        if (_hybrid is null || _generations is null || string.IsNullOrEmpty(sessionId) ||
            _options.EntryTtl(tier, HaloPsaCacheTags.IsWebhookCovered(tags)) is not { } ttl) {
            return await fetch(cancellationToken).ConfigureAwait(false);
        }

        var stamps = await _generations.GetAsync(TagKeys(tenant, ScopeTags(sessionId, tier, tags)), cancellationToken).ConfigureAwait(false);
        if (stamps is null) {
            Metrics.Bypass();
            return await fetch(cancellationToken).ConfigureAwait(false);
        }

        var key = EntryKey(tenant, sessionId, tier, ttl, operation, keyMaterial, stamps);
        var state = new FetchState<T>(fetch, _clock, _options.MaxEntryBytes);
        var entry = await _hybrid.GetOrCreateAsync(
            key,
            state,
            static async (s, context, ct) => {
                s.Fetched = true;
                var read = new CachedRead<T> { Value = await s.Fetch(ct).ConfigureAwait(false), CachedAt = s.Clock.GetUtcNow() };
                // HybridCache would still keep an oversize value in L1 (unserialized), so turn off both writes.
                if (JsonSerializer.SerializeToUtf8Bytes(read).Length > s.MaxEntryBytes) {
                    s.Oversize = true;
                    context.Flags = (context.Flags ?? HybridCacheEntryFlags.None)
                        | HybridCacheEntryFlags.DisableLocalCacheWrite | HybridCacheEntryFlags.DisableDistributedCacheWrite;
                }
                return read;
            },
            _entryOptions[ttl],
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (state.Fetched) {
            Metrics.Miss(tier);
            if (state.Oversize) {
                Metrics.TooLarge();
            }
        } else {
            Metrics.Hit(tier);
            HaloPsaCacheObservation.RecordHit(entry.CachedAt);
        }
        return entry.Value;
    }

    private static string WebhookReads(HaloPsaCacheOptions options) =>
        !options.CachesWebhookCoveredReads ? "off"
        : options.Mode == HaloPsaCacheMode.Redis ? ((long)options.WebhookTtl.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s"
        : "tier-ttl";

    internal static string TenantKey(HaloPsaConfig config) => config.Url + "|" + config.GetTenant();

    /// <summary>Evicts entries carrying any of <paramref name="tags"/>, and all SQL results.</summary>
    internal Task<bool> InvalidateAsync(string tenant, IEnumerable<string> tags, CancellationToken cancellationToken) =>
        BumpAsync(tenant, tags.Append(HaloPsaCacheTags.Sql), HaloPsaEvictionScope.Resource, cancellationToken);

    /// <summary>Evicts every non-reference entry for the tenant plus everything cached for the session.</summary>
    internal Task<bool> InvalidateAfterUntypedWriteAsync(string tenant, string? sessionId, CancellationToken cancellationToken) =>
        BumpAsync(tenant,
            string.IsNullOrEmpty(sessionId) ? [HaloPsaCacheTags.Mutable] : [HaloPsaCacheTags.Mutable, HaloPsaCacheTags.Identity(sessionId)],
            HaloPsaEvictionScope.Global,
            cancellationToken);

    internal Task<bool> ClearSessionAsync(string tenant, string? sessionId, CancellationToken cancellationToken) =>
        string.IsNullOrEmpty(sessionId)
            ? Task.FromResult(false)
            : BumpAsync(tenant, [HaloPsaCacheTags.Identity(sessionId)], HaloPsaEvictionScope.Session, cancellationToken);

    private async Task<bool> BumpAsync(
        string tenant, IEnumerable<string> tags, HaloPsaEvictionScope scope, CancellationToken cancellationToken) {
        if (_generations is null) {
            return false;
        }
        var keys = TagKeys(tenant, tags.Distinct(StringComparer.Ordinal).ToList());
        var bumped = await _generations.BumpAsync(keys, cancellationToken).ConfigureAwait(false);
        if (bumped) {
            Metrics.Evicted(keys.Count, scope);
        }
        return bumped;
    }

    private static List<string> ScopeTags(string sessionId, HaloPsaCacheTier tier, IReadOnlyCollection<string> tags) {
        var scope = new List<string>(tags.Count + 2) { HaloPsaCacheTags.Identity(sessionId) };
        if (tier != HaloPsaCacheTier.Reference) {
            scope.Add(HaloPsaCacheTags.Mutable);
        }
        scope.AddRange(tags
            .Concat(tags.Select(HaloPsaCacheTags.ResourceOf).OfType<string>().Select(HaloPsaCacheTags.Resource))
            .Where(t => !scope.Contains(t, StringComparer.Ordinal)));
        return scope;
    }

    internal static List<string> TagKeys(string tenant, IReadOnlyList<string> tags) =>
        tags.Select(tag => Hash("g", tenant, tag)).ToList();

    private static string EntryKey(
        string tenant, string sessionId, HaloPsaCacheTier tier, TimeSpan ttl, string operation, string keyMaterial, string[] stamps) =>
        "hc:" + Hash(
            "e",
            tenant,
            sessionId,
            tier.ToString(),
            ((long)ttl.TotalSeconds).ToString(CultureInfo.InvariantCulture),
            operation,
            keyMaterial,
            string.Join(',', stamps));

    private static string Hash(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Concat(parts.Select(p => p.Length.ToString(CultureInfo.InvariantCulture) + ":" + p)))));

    internal static string CanonicalQuery(IReadOnlyDictionary<string, string>? queryParams) =>
        queryParams is null
            ? ""
            : string.Join('&', queryParams
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));

    /// <summary>Trims and collapses whitespace outside quoted literals and identifiers.</summary>
    internal static string NormalizeSql(string sql) {
        ArgumentNullException.ThrowIfNull(sql);
        var sb = new StringBuilder(sql.Length);
        char? quote = null;
        var pendingSpace = false;
        foreach (var c in sql.Trim()) {
            if (quote is null && char.IsWhiteSpace(c)) {
                pendingSpace = true;
                continue;
            }
            if (pendingSpace) {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(c);
            if (quote is null) {
                quote = c switch { '\'' => '\'', '"' => '"', '[' => ']', _ => null };
            } else if (c == quote) {
                quote = null;
            }
        }
        return sb.ToString();
    }

    public void Dispose() {
        _services?.Dispose();
        _memoryGenerations?.Dispose();
    }

    private sealed class FetchState<T>(Func<CancellationToken, Task<T>> fetch, TimeProvider clock, long maxEntryBytes) {
        public Func<CancellationToken, Task<T>> Fetch { get; } = fetch;
        public TimeProvider Clock { get; } = clock;
        public long MaxEntryBytes { get; } = maxEntryBytes;
        public bool Fetched { get; set; }
        public bool Oversize { get; set; }
    }
}
