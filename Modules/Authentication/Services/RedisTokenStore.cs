using HaloPsaMcp.Modules.Authentication.Models;
using Microsoft.AspNetCore.DataProtection;
using StackExchange.Redis;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// Redis-backed <see cref="ITokenStore"/> for multi-replica HTTP/Kubernetes deployments.
/// Session payloads are encrypted with DataProtection before write (TLS + network policy still required).
/// </summary>
/// <remarks>
/// Keys: <c>session:{sessionId}</c> holds the encrypted entry; <c>access:{sha256}</c>,
/// <c>refresh:{sha256}</c> and <c>refresh-rotated:{sha256}</c> map token hashes to the session id.
/// Raw MCP tokens are never written.
/// </remarks>
internal sealed class RedisTokenStore : ITokenStore {
    private const int MaxSessions = 5000;
    private const int MaxWriteAttempts = 5;
    private const string SessionKeyPrefix = "halopsa:mcp:session:";
    private const string AccessKeyPrefix = "halopsa:mcp:access:";
    private const string RefreshKeyPrefix = "halopsa:mcp:refresh:";
    private const string RotatedRefreshKeyPrefix = "halopsa:mcp:refresh-rotated:";
    private const string LatestSessionKey = "halopsa:mcp:latest";
    private const string SessionIndexKey = "halopsa:mcp:session-index";

    private readonly IConnectionMultiplexer _redis;
    private readonly ILogger<RedisTokenStore> _logger;
    private readonly IDatabase _db;
    private readonly TokenEntryProtector _protector;
    private readonly TimeProvider _time;

    public string Backend => "redis";

    public RedisTokenStore(
        IConnectionMultiplexer redis,
        IDataProtectionProvider dataProtectionProvider,
        ILogger<RedisTokenStore> logger,
        TimeProvider? timeProvider = null) {
        _redis = redis;
        _logger = logger;
        _db = redis.GetDatabase();
        _protector = new TokenEntryProtector(dataProtectionProvider);
        _time = timeProvider ?? TimeProvider.System;
    }

    private long NowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    public async Task<IssuedTokens> CreateSessionAsync(string haloPsaAccess, string? haloPsaRefresh, long expiresAt, string? clientId = null, bool desktop = false) {
        await EnforceCapAsync().ConfigureAwait(false);

        var now = NowMs;
        var entry = SessionTokens.NewSession(haloPsaAccess, haloPsaRefresh, expiresAt, now, out var issued) with { ClientId = clientId, Desktop = desktop };
        var tran = _db.CreateTransaction();
        var ops = new List<Task>();
        AddSessionWrites(tran, ops, entry, now);
        if (desktop) {
            ops.Add(tran.StringSetAsync(LatestSessionKey, entry.SessionId));
        }
        await CommitAsync(tran, ops).ConfigureAwait(false);

        _logger.LogInformation("MCP session created | mcpToken={Hint}", SecretRedactor.Hint(issued.AccessToken));
        return issued;
    }

    public async Task<UserTokenEntry?> GetTokenAsync(string mcpToken, CancellationToken cancellationToken = default) {
        var hash = SessionTokens.Hash(mcpToken);
        var sessionId = await _db.StringGetAsync(AccessKey(hash)).WaitAsync(cancellationToken).ConfigureAwait(false);
        var entry = sessionId.IsNullOrEmpty
            ? await MigrateLegacySessionAsync(mcpToken, cancellationToken).ConfigureAwait(false)
            : await GetSessionAsync(sessionId!, cancellationToken).ConfigureAwait(false);
        return entry is not null &&
            string.Equals(entry.AccessTokenHash, hash, StringComparison.Ordinal) &&
            SessionValidity.HasCurrentAccessToken(entry, NowMs)
            ? entry
            : null;
    }

    public async Task<UserTokenEntry?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default) {
        var raw = await _db.StringGetAsync(SessionKey(sessionId)).WaitAsync(cancellationToken).ConfigureAwait(false);
        var entry = raw.IsNullOrEmpty ? null : _protector.Unprotect(raw!);
        return entry is { IsLegacy: false } ? entry : null;
    }

    public async Task<UserTokenEntry?> GetDefaultTokenAsync(CancellationToken cancellationToken = default) {
        if (TokenStoreRuntime.DisableDefaultFallback) {
            return null;
        }
        var latest = await _db.StringGetAsync(LatestSessionKey).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (latest.IsNullOrEmpty) {
            return null;
        }
        var value = (string)latest!;
        var entry = value.StartsWith(SessionTokens.AccessTokenPrefix, StringComparison.Ordinal)
            ? await MigrateLegacySessionAsync(value, cancellationToken).ConfigureAwait(false)
            : await GetSessionAsync(value, cancellationToken).ConfigureAwait(false);
        return entry is { Desktop: true } && SessionValidity.IsUsable(entry, NowMs) ? entry : null;
    }

    public async Task<bool> IsValidSessionAsync(string mcpToken, CancellationToken cancellationToken = default) {
        var entry = await GetTokenAsync(mcpToken, cancellationToken).ConfigureAwait(false);
        return entry is not null && SessionValidity.IsUsable(entry, NowMs);
    }

    public async Task UpdateSessionTokensAsync(
        string sessionId, string newHaloAccess, string newHaloRefresh, long newExpiresAt) {
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++) {
            var raw = await _db.StringGetAsync(SessionKey(sessionId)).ConfigureAwait(false);
            var existing = raw.IsNullOrEmpty ? null : _protector.Unprotect(raw!);
            if (existing is null || existing.IsLegacy) {
                _logger.LogWarning("Refresh-update for unknown session | session={Hint}", SecretRedactor.Hint(sessionId));
                return;
            }
            var updated = existing with {
                AccessToken = newHaloAccess,
                RefreshToken = newHaloRefresh,
                ExpiresAt = newExpiresAt
            };
            var tran = _db.CreateTransaction();
            tran.AddCondition(Condition.StringEqual(SessionKey(sessionId), raw));
            var ops = new List<Task>();
            AddSessionWrites(tran, ops, updated, NowMs);
            if (await CommitAsync(tran, ops).ConfigureAwait(false)) {
                return;
            }
        }
        _logger.LogWarning("Refresh-update lost to concurrent writes | session={Hint}", SecretRedactor.Hint(sessionId));
    }

    public async Task<RefreshRedemption> RedeemRefreshTokenAsync(
        string mcpRefresh, CancellationToken cancellationToken = default) {
        var hash = SessionTokens.Hash(mcpRefresh);
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++) {
            var sessionIdValue = await _db.StringGetAsync(RefreshKey(hash)).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (sessionIdValue.IsNullOrEmpty) {
                if (await MigrateLegacyRefreshAsync(mcpRefresh, hash, cancellationToken).ConfigureAwait(false)) {
                    continue;
                }
                return await RevokeIfRotatedAsync(hash).ConfigureAwait(false);
            }

            var sessionId = (string)sessionIdValue!;
            var raw = await _db.StringGetAsync(SessionKey(sessionId)).WaitAsync(cancellationToken).ConfigureAwait(false);
            var current = raw.IsNullOrEmpty ? null : _protector.Unprotect(raw!);
            if (current is null || !string.Equals(current.McpRefreshTokenHash, hash, StringComparison.Ordinal)) {
                return new RefreshRedemption(RefreshRedemptionStatus.Unknown);
            }

            var now = NowMs;
            if (SessionValidity.IsPastMaxAge(current, now)) {
                await DeleteSessionAsync(sessionId).ConfigureAwait(false);
                return new RefreshRedemption(RefreshRedemptionStatus.SessionExpired);
            }

            var issued = SessionTokens.Issue(sessionId, now);
            var rotated = SessionTokens.Apply(current, issued);
            var tran = _db.CreateTransaction();
            tran.AddCondition(Condition.StringEqual(RefreshKey(hash), sessionId));
            tran.AddCondition(Condition.StringEqual(SessionKey(sessionId), raw));
            var ops = new List<Task> {
                tran.KeyDeleteAsync(RefreshKey(hash)),
                tran.StringSetAsync(RotatedRefreshKey(hash), sessionId, SessionTtl(rotated, now))
            };
            if (current.AccessTokenHash is { } oldAccessHash) {
                ops.Add(tran.KeyDeleteAsync(AccessKey(oldAccessHash)));
            }
            AddSessionWrites(tran, ops, rotated, now);
            if (await CommitAsync(tran, ops).ConfigureAwait(false)) {
                return new RefreshRedemption(RefreshRedemptionStatus.Rotated, issued, rotated);
            }
        }
        return new RefreshRedemption(RefreshRedemptionStatus.Unknown);
    }

    public async Task<bool> InvalidateSessionAsync(string sessionId) {
        if (!await DeleteSessionAsync(sessionId).ConfigureAwait(false)) {
            return false;
        }
        _logger.LogInformation("MCP session removed | session={Hint}", SecretRedactor.Hint(sessionId));
        return true;
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default) {
        var members = await _db.SetMembersAsync(SessionIndexKey).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (members.Length == 0) {
            return 0;
        }
        var payloads = await _db.StringGetAsync(members.Select(m => (RedisKey)SessionKey(m!)).ToArray())
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        var gone = members.Where((_, i) => payloads[i].IsNullOrEmpty).ToArray();
        if (gone.Length == 0) {
            return 0;
        }
        return (int)await _db.SetRemoveAsync(SessionIndexKey, gone).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> HasValidTokensAsync(CancellationToken cancellationToken = default) =>
        await GetActiveSessionCountAsync(cancellationToken).ConfigureAwait(false) > 0;

    public async Task<int> GetSessionCountAsync(CancellationToken cancellationToken = default) =>
        (int)await _db.SetLengthAsync(SessionIndexKey).WaitAsync(cancellationToken).ConfigureAwait(false);

    public async Task<int> GetActiveSessionCountAsync(CancellationToken cancellationToken = default) {
        var members = await _db.SetMembersAsync(SessionIndexKey).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (members.Length == 0) {
            return 0;
        }
        var payloads = await _db.StringGetAsync(members.Select(m => (RedisKey)SessionKey(m!)).ToArray())
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        var now = NowMs;
        return payloads.Count(p => !p.IsNullOrEmpty && _protector.Unprotect(p!) is { } entry && SessionValidity.IsUsable(entry, now));
    }

    public async ValueTask<bool> CheckHealthAsync(CancellationToken cancellationToken = default) {
        try {
            var latency = await _redis.GetDatabase().PingAsync().ConfigureAwait(false);
            return latency >= TimeSpan.Zero;
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Redis health check failed");
            return false;
        }
    }

    public void Dispose() {
        _redis.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<RefreshRedemption> RevokeIfRotatedAsync(string refreshHash) {
        var sessionId = await _db.StringGetAsync(RotatedRefreshKey(refreshHash)).ConfigureAwait(false);
        if (sessionId.IsNullOrEmpty) {
            return new RefreshRedemption(RefreshRedemptionStatus.Unknown);
        }
        await DeleteSessionAsync(sessionId!).ConfigureAwait(false);
        return new RefreshRedemption(RefreshRedemptionStatus.Reused);
    }

    /// <summary>Moves a session written under its raw bearer token to the hashed layout.</summary>
    private async Task<UserTokenEntry?> MigrateLegacySessionAsync(string rawAccessToken, CancellationToken cancellationToken) {
        if (!rawAccessToken.StartsWith(SessionTokens.AccessTokenPrefix, StringComparison.Ordinal)) {
            return null;
        }
        var legacyKey = SessionKey(rawAccessToken);
        var raw = await _db.StringGetAsync(legacyKey).WaitAsync(cancellationToken).ConfigureAwait(false);
        var legacy = raw.IsNullOrEmpty ? null : _protector.Unprotect(raw!);
        if (legacy is not { IsLegacy: true }) {
            return null;
        }

        var now = NowMs;
        var migrated = SessionTokens.MigrateLegacy(legacy, rawAccessToken, now);
        var tran = _db.CreateTransaction();
        tran.AddCondition(Condition.StringEqual(legacyKey, raw));
        var ops = new List<Task> {
            tran.KeyDeleteAsync(legacyKey),
            tran.SetRemoveAsync(SessionIndexKey, rawAccessToken)
        };
        if (!string.IsNullOrEmpty(legacy.LegacyMcpRefreshToken)) {
            ops.Add(tran.KeyDeleteAsync(RefreshKey(legacy.LegacyMcpRefreshToken)));
        }
        AddSessionWrites(tran, ops, migrated, now);
        if (!await CommitAsync(tran, ops).ConfigureAwait(false)) {
            var sessionId = await _db.StringGetAsync(AccessKey(SessionTokens.Hash(rawAccessToken))).ConfigureAwait(false);
            return sessionId.IsNullOrEmpty ? null : await GetSessionAsync(sessionId!, cancellationToken).ConfigureAwait(false);
        }

        if (await _db.StringGetAsync(LatestSessionKey).ConfigureAwait(false) == rawAccessToken) {
            await _db.StringSetAsync(LatestSessionKey, migrated.SessionId).ConfigureAwait(false);
        }

        _logger.LogInformation("Migrated legacy session to hashed keys | mcpToken={Hint}", SecretRedactor.Hint(rawAccessToken));
        return migrated;
    }

    private async Task<bool> MigrateLegacyRefreshAsync(string rawRefresh, string refreshHash, CancellationToken cancellationToken) {
        if (!rawRefresh.StartsWith(SessionTokens.RefreshTokenPrefix, StringComparison.Ordinal)) {
            return false;
        }
        var rawAccess = await _db.StringGetAsync(RefreshKey(rawRefresh)).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (rawAccess.IsNullOrEmpty) {
            return false;
        }
        var migrated = await MigrateLegacySessionAsync(rawAccess!, cancellationToken).ConfigureAwait(false);
        return migrated is not null && string.Equals(migrated.McpRefreshTokenHash, refreshHash, StringComparison.Ordinal);
    }

    private void AddSessionWrites(ITransaction tran, List<Task> ops, UserTokenEntry entry, long nowMs) {
        var ttl = SessionTtl(entry, nowMs);
        ops.Add(tran.StringSetAsync(SessionKey(entry.SessionId), _protector.Protect(entry), ttl));
        if (entry.AccessTokenHash is { } accessHash && entry.AccessExpiresAt > nowMs) {
            var accessTtl = TimeSpan.FromMilliseconds(entry.AccessExpiresAt - nowMs);
            ops.Add(tran.StringSetAsync(AccessKey(accessHash), entry.SessionId, accessTtl < ttl ? accessTtl : ttl));
        }
        if (entry.McpRefreshTokenHash is { } refreshHash) {
            ops.Add(tran.StringSetAsync(RefreshKey(refreshHash), entry.SessionId, ttl));
        }
        ops.Add(tran.SetAddAsync(SessionIndexKey, entry.SessionId));
    }

    private static async Task<bool> CommitAsync(ITransaction tran, List<Task> ops) {
        if (!await tran.ExecuteAsync().ConfigureAwait(false)) {
            return false;
        }
        await Task.WhenAll(ops).ConfigureAwait(false);
        return true;
    }

    private async Task EnforceCapAsync() {
        var count = await _db.SetLengthAsync(SessionIndexKey).ConfigureAwait(false);
        if (count < MaxSessions) {
            return;
        }
        var victims = (int)(count - MaxSessions + 1);
        for (var i = 0; i < victims; i++) {
            var member = await _db.SetPopAsync(SessionIndexKey).ConfigureAwait(false);
            if (member.IsNullOrEmpty) {
                break;
            }
            await DeleteSessionAsync(member!).ConfigureAwait(false);
        }
    }

    private async Task<bool> DeleteSessionAsync(string indexMember) {
        var raw = await _db.StringGetAsync(SessionKey(indexMember)).ConfigureAwait(false);
        var entry = raw.IsNullOrEmpty ? null : _protector.Unprotect(raw!);
        var batch = _db.CreateBatch();
        var tasks = new List<Task> {
            batch.KeyDeleteAsync(SessionKey(indexMember)),
            batch.SetRemoveAsync(SessionIndexKey, indexMember)
        };
        if (entry?.AccessTokenHash is { } accessHash) {
            tasks.Add(batch.KeyDeleteAsync(AccessKey(accessHash)));
        }
        if (entry?.McpRefreshTokenHash is { } refreshHash) {
            tasks.Add(batch.KeyDeleteAsync(RefreshKey(refreshHash)));
        }
        if (entry?.LegacyMcpRefreshToken is { Length: > 0 } legacyRefresh) {
            tasks.Add(batch.KeyDeleteAsync(RefreshKey(legacyRefresh)));
        }
        batch.Execute();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return !raw.IsNullOrEmpty;
    }

    private static string SessionKey(string sessionId) => SessionKeyPrefix + sessionId;

    private static string AccessKey(string accessHash) => AccessKeyPrefix + accessHash;

    private static string RefreshKey(string refreshHashOrLegacyToken) => RefreshKeyPrefix + refreshHashOrLegacyToken;

    private static string RotatedRefreshKey(string refreshHash) => RotatedRefreshKeyPrefix + refreshHash;

    private static TimeSpan SessionTtl(UserTokenEntry entry, long nowMs) {
        var ttl = TimeSpan.FromMilliseconds(Math.Max(SessionValidity.SessionEndsAt(entry) - nowMs, 1000));
        if (!string.IsNullOrWhiteSpace(entry.RefreshToken)) {
            return ttl;
        }
        var remainingMs = entry.ExpiresAt - nowMs;
        var haloAccessTtl = remainingMs <= 0 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(remainingMs);
        return haloAccessTtl < ttl ? haloAccessTtl : ttl;
    }
}
