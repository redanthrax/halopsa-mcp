using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using StackExchange.Redis;

namespace HaloPsaMcp.Modules.HaloPsa.Caching;

/// <summary>
/// HybridCache L2 over the shared Redis connection. Keys are SHA-256 hashed and values are
/// encrypted with DataProtection. Failures are logged and treated as misses.
/// </summary>
internal sealed class EncryptedRedisDistributedCache : IDistributedCache {
    internal const string KeyPrefix = "halopsa:cache:v:";
    internal const string ProtectorPurpose = "HaloPsaMcp.ReadCache.v1";

    private readonly IConnectionMultiplexer _redis;
    private readonly IDataProtector _protector;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public EncryptedRedisDistributedCache(
        IConnectionMultiplexer redis, IDataProtectionProvider dataProtection, TimeProvider clock, ILogger logger) {
        _redis = redis;
        _protector = dataProtection.CreateProtector(ProtectorPurpose);
        _clock = clock;
        _logger = logger;
    }

    internal static string RedisKey(string key) =>
        KeyPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public byte[]? Get(string key) => GetAsync(key).GetAwaiter().GetResult();

    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default) {
        try {
            var raw = await _redis.GetDatabase().StringGetAsync(RedisKey(key)).WaitAsync(token).ConfigureAwait(false);
            return raw.IsNullOrEmpty ? null : _protector.Unprotect((byte[])raw!);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.CacheBackendFailed("read", ex.GetType().Name);
            return null;
        }
    }

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) =>
        SetAsync(key, value, options).GetAwaiter().GetResult();

    public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);
        try {
            await _redis.GetDatabase()
                .StringSetAsync(RedisKey(key), _protector.Protect(value), Expiry(options))
                .WaitAsync(token).ConfigureAwait(false);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.CacheBackendFailed("write", ex.GetType().Name);
        }
    }

    public void Refresh(string key) {
    }

    public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

    public void Remove(string key) => RemoveAsync(key).GetAwaiter().GetResult();

    public async Task RemoveAsync(string key, CancellationToken token = default) {
        try {
            await _redis.GetDatabase().KeyDeleteAsync(RedisKey(key)).WaitAsync(token).ConfigureAwait(false);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.CacheBackendFailed("remove", ex.GetType().Name);
        }
    }

    private TimeSpan Expiry(DistributedCacheEntryOptions options) {
        var expiry = options.AbsoluteExpirationRelativeToNow
            ?? (options.AbsoluteExpiration - _clock.GetUtcNow())
            ?? options.SlidingExpiration
            ?? TimeSpan.FromMinutes(5);
        return expiry > TimeSpan.Zero ? expiry : TimeSpan.FromSeconds(1);
    }
}
