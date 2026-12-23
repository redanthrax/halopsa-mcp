using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Common.Models;
using Microsoft.AspNetCore.DataProtection;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// File-backed <see cref="ITokenStore"/> for single-instance deployments (stdio, Docker,
/// single-replica Kubernetes). Encrypts tokens.json at rest via DataProtection.
/// </summary>
internal sealed class FileTokenStore : ITokenStore {
    private const int MaxSessions = 5000;

    private readonly string _tokenFilePath;
    private readonly ILogger<FileTokenStore> _logger;
    private readonly IDataProtector _protector;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly ConcurrentDictionary<string, UserTokenEntry> _memoryCache = new();
    private readonly FileSystemWatcher? _watcher;
    private string? _lastPersistedPayload;
    private Timer? _reloadDebounce;
    private static readonly TimeSpan ReloadDebounce = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions JsonOptions = new() {
        WriteIndented = false
    };

    public string Backend => "file";

    public FileTokenStore(
        AppConfig config,
        IDataProtectionProvider dpProvider,
        ILogger<FileTokenStore> logger,
        TimeProvider? timeProvider = null) {
        _tokenFilePath = config.HaloPsa.TokenStorePath;
        _logger = logger;
        _protector = dpProvider.CreateProtector("HaloPsaMcp.TokenStorage.v1");
        _time = timeProvider ?? TimeProvider.System;

        var directory = Path.GetDirectoryName(_tokenFilePath);
        if (!string.IsNullOrEmpty(directory)) {
            Directory.CreateDirectory(directory);
        }

        LoadTokensFromDisk();

        try {
            var dir = Path.GetDirectoryName(_tokenFilePath);
            var name = Path.GetFileName(_tokenFilePath);
            if (!string.IsNullOrEmpty(dir) && !string.IsNullOrEmpty(name)) {
                _watcher = new FileSystemWatcher(dir, name) {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                    EnableRaisingEvents = true
                };
                _watcher.Changed += OnTokenFileChanged;
                _watcher.Created += OnTokenFileChanged;
                _watcher.Renamed += OnTokenFileChanged;
            }
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Could not start token-file watcher; cross-process token sync disabled");
        }
    }

    private long NowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    public async Task<IssuedTokens> CreateSessionAsync(string haloPsaAccess, string? haloPsaRefresh, long expiresAt, string? clientId = null, bool desktop = false) {
        var entry = SessionTokens.NewSession(haloPsaAccess, haloPsaRefresh, expiresAt, NowMs, out var issued) with { ClientId = clientId, Desktop = desktop };
        await _fileLock.WaitAsync().ConfigureAwait(false);
        try {
            EnforceCap();
            _memoryCache[entry.SessionId] = entry;
            await PersistLockedAsync().ConfigureAwait(false);
        } finally {
            _fileLock.Release();
        }
        _logger.LogInformation("MCP session created | mcpToken={Hint}", SecretRedactor.Hint(issued.AccessToken));
        return issued;
    }

    public Task<UserTokenEntry?> GetTokenAsync(string mcpToken, CancellationToken cancellationToken = default) {
        var hash = SessionTokens.Hash(mcpToken);
        var now = NowMs;
        var entry = _memoryCache.Values.FirstOrDefault(e =>
            string.Equals(e.AccessTokenHash, hash, StringComparison.Ordinal));
        return Task.FromResult(entry is not null && SessionValidity.HasCurrentAccessToken(entry, now) ? entry : null);
    }

    public Task<UserTokenEntry?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default) {
        _memoryCache.TryGetValue(sessionId, out var entry);
        return Task.FromResult(entry);
    }

    public Task<UserTokenEntry?> GetDefaultTokenAsync(CancellationToken cancellationToken = default) {
        if (TokenStoreRuntime.DisableDefaultFallback) {
            return Task.FromResult<UserTokenEntry?>(null);
        }
        var now = NowMs;
        var best = _memoryCache.Values
            .Where(e => e.Desktop && SessionValidity.IsUsable(e, now))
            .OrderByDescending(e => e.ExpiresAt)
            .FirstOrDefault();
        return Task.FromResult(best);
    }

    public async Task<bool> IsValidSessionAsync(string mcpToken, CancellationToken cancellationToken = default) {
        var entry = await GetTokenAsync(mcpToken, cancellationToken).ConfigureAwait(false);
        return entry is not null && SessionValidity.IsUsable(entry, NowMs);
    }

    public async Task UpdateSessionTokensAsync(
        string sessionId, string newHaloAccess, string newHaloRefresh, long newExpiresAt) {
        await _fileLock.WaitAsync().ConfigureAwait(false);
        try {
            if (!_memoryCache.TryGetValue(sessionId, out var existing)) {
                _logger.LogWarning("Refresh-update for unknown session | session={Hint}", SecretRedactor.Hint(sessionId));
                return;
            }
            _memoryCache[sessionId] = existing with {
                AccessToken = newHaloAccess,
                RefreshToken = newHaloRefresh,
                ExpiresAt = newExpiresAt
            };
            await PersistLockedAsync().ConfigureAwait(false);
        } finally {
            _fileLock.Release();
        }
    }

    public async Task<RefreshRedemption> RedeemRefreshTokenAsync(
        string mcpRefresh, CancellationToken cancellationToken = default) {
        var hash = SessionTokens.Hash(mcpRefresh);
        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            var now = NowMs;
            var current = _memoryCache.Values.FirstOrDefault(e =>
                string.Equals(e.McpRefreshTokenHash, hash, StringComparison.Ordinal));
            if (current is null) {
                var reused = _memoryCache.Values.FirstOrDefault(e =>
                    e.RotatedRefreshTokenHashes?.Contains(hash, StringComparer.Ordinal) == true);
                if (reused is null) {
                    return new RefreshRedemption(RefreshRedemptionStatus.Unknown);
                }
                _memoryCache.TryRemove(reused.SessionId, out _);
                await PersistLockedAsync().ConfigureAwait(false);
                return new RefreshRedemption(RefreshRedemptionStatus.Reused);
            }

            if (SessionValidity.IsPastMaxAge(current, now)) {
                _memoryCache.TryRemove(current.SessionId, out _);
                await PersistLockedAsync().ConfigureAwait(false);
                return new RefreshRedemption(RefreshRedemptionStatus.SessionExpired);
            }

            var issued = SessionTokens.Issue(current.SessionId, now);
            var rotated = SessionTokens.Apply(current, issued) with {
                RotatedRefreshTokenHashes = [.. current.RotatedRefreshTokenHashes ?? [], hash]
            };
            _memoryCache[current.SessionId] = rotated;
            await PersistLockedAsync().ConfigureAwait(false);
            return new RefreshRedemption(RefreshRedemptionStatus.Rotated, issued, rotated);
        } finally {
            _fileLock.Release();
        }
    }

    public async Task<bool> InvalidateSessionAsync(string sessionId) {
        await _fileLock.WaitAsync().ConfigureAwait(false);
        try {
            if (!_memoryCache.TryRemove(sessionId, out _)) {
                return false;
            }
            await PersistLockedAsync().ConfigureAwait(false);
        } finally {
            _fileLock.Release();
        }
        _logger.LogInformation("MCP session removed | session={Hint}", SecretRedactor.Hint(sessionId));
        return true;
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default) {
        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            var now = NowMs;
            var removed = _memoryCache
                .Where(x => !SessionValidity.IsUsable(x.Value, now))
                .ToArray()
                .Count(kvp => _memoryCache.TryRemove(kvp.Key, out _));
            if (removed > 0) {
                await PersistLockedAsync().ConfigureAwait(false);
            }
            return removed;
        } finally {
            _fileLock.Release();
        }
    }

    public Task<bool> HasValidTokensAsync(CancellationToken cancellationToken = default) {
        var now = NowMs;
        return Task.FromResult(_memoryCache.Values.Any(e =>
            (TokenStoreRuntime.DisableDefaultFallback || e.Desktop) && SessionValidity.IsUsable(e, now)));
    }

    public Task<int> GetSessionCountAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_memoryCache.Count);

    public Task<int> GetActiveSessionCountAsync(CancellationToken cancellationToken = default) {
        var now = NowMs;
        return Task.FromResult(_memoryCache.Values.Count(e => SessionValidity.IsUsable(e, now)));
    }

    public ValueTask<bool> CheckHealthAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(true);

    public void Dispose() {
        _watcher?.Dispose();
        _reloadDebounce?.Dispose();
        _fileLock.Dispose();
        GC.SuppressFinalize(this);
    }

    private void OnTokenFileChanged(object sender, FileSystemEventArgs e) {
        _reloadDebounce?.Dispose();
        _reloadDebounce = new Timer(_ => _ = ReloadIfChangedAsync(), null, ReloadDebounce, Timeout.InfiniteTimeSpan);
    }

    private async Task ReloadIfChangedAsync() {
        try {
            await _fileLock.WaitAsync().ConfigureAwait(false);
        } catch (ObjectDisposedException) {
            return;
        }
        try {
            if (!File.Exists(_tokenFilePath)) {
                return;
            }
            string raw;
            try {
                raw = await File.ReadAllTextAsync(_tokenFilePath).ConfigureAwait(false);
            } catch (IOException) {
                return;
            }

            if (string.Equals(raw, _lastPersistedPayload, StringComparison.Ordinal)) {
                return;
            }

            string json;
            try {
                json = _protector.Unprotect(raw);
            } catch (CryptographicException) {
                _logger.LogWarning("Token store at {Path} could not be decrypted with the current key ring; keeping the sessions in memory", _tokenFilePath);
                return;
            }

            Dictionary<string, UserTokenEntry>? incoming;
            try {
                incoming = JsonSerializer.Deserialize<Dictionary<string, UserTokenEntry>>(json);
            } catch (JsonException ex) {
                _logger.LogWarning(ex, "Token file changed but content is unparseable; ignoring");
                return;
            }
            if (incoming is null) {
                return;
            }

            var migrated = MigrateLegacyEntries(incoming);
            foreach (var kvp in incoming) {
                _memoryCache[kvp.Key] = kvp.Value;
            }
            foreach (var key in _memoryCache.Keys.Where(k => !incoming.ContainsKey(k)).ToArray()) {
                _memoryCache.TryRemove(key, out _);
            }
            _lastPersistedPayload = raw;
            _logger.LogInformation("Reloaded token store from disk | sessions={Total}", _memoryCache.Count);
            if (migrated) {
                await PersistLockedAsync().ConfigureAwait(false);
            }
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Token-file reload failed");
        } finally {
            _fileLock.Release();
        }
    }

    /// <summary>Re-keys entries written before tokens were hashed (keyed by the raw bearer) by session id.</summary>
    private bool MigrateLegacyEntries(Dictionary<string, UserTokenEntry> entries) {
        var legacy = entries.Where(kvp => kvp.Value.IsLegacy).ToArray();
        var now = NowMs;
        foreach (var (rawAccessToken, entry) in legacy) {
            entries.Remove(rawAccessToken);
            var migrated = SessionTokens.MigrateLegacy(entry, rawAccessToken, now);
            entries[migrated.SessionId] = migrated;
        }
        if (legacy.Length > 0) {
            _logger.LogInformation("Migrated {Count} legacy session(s) to hashed tokens", legacy.Length);
        }
        return legacy.Length > 0;
    }

    private void EnforceCap() {
        if (_memoryCache.Count < MaxSessions) {
            return;
        }
        var victims = _memoryCache
            .OrderBy(kvp => kvp.Value.ExpiresAt)
            .Take(_memoryCache.Count - MaxSessions + 1)
            .Select(kvp => kvp.Key)
            .ToArray();
        foreach (var v in victims) {
            _memoryCache.TryRemove(v, out _);
        }
    }

    private async Task PersistAsync() {
        await _fileLock.WaitAsync().ConfigureAwait(false);
        try {
            await PersistLockedAsync().ConfigureAwait(false);
        } finally {
            _fileLock.Release();
        }
    }

    private async Task PersistLockedAsync() {
        try {
            var json = JsonSerializer.Serialize(_memoryCache, JsonOptions);
            var protectedPayload = _protector.Protect(json);
            await File.WriteAllTextAsync(_tokenFilePath, protectedPayload).ConfigureAwait(false);
            _lastPersistedPayload = protectedPayload;
            UnixFilePermissions.TrySetUserReadWrite(_tokenFilePath);
        } catch (Exception ex) {
            _logger.LogError(ex, "Failed to persist token store");
        }
    }

    private void LoadTokensFromDisk() {
        if (!File.Exists(_tokenFilePath)) {
            return;
        }
        var needsPersist = false;
        _fileLock.Wait();
        try {
            var raw = File.ReadAllText(_tokenFilePath);
            _lastPersistedPayload = raw;
            string json;
            try {
                json = _protector.Unprotect(raw);
            } catch (CryptographicException) {
                _logger.LogWarning("Token store at {Path} could not be decrypted with the current key ring; starting empty", _tokenFilePath);
                return;
            }
            var tokens = JsonSerializer.Deserialize<Dictionary<string, UserTokenEntry>>(json);
            if (tokens != null) {
                needsPersist |= MigrateLegacyEntries(tokens);
                foreach (var kvp in tokens) {
                    _memoryCache[kvp.Key] = kvp.Value;
                }
                _logger.LogInformation("Loaded {Count} session(s) from {Path}",
                    _memoryCache.Count, _tokenFilePath);
            }
        } catch (JsonException ex) {
            _logger.LogWarning(ex, "Corrupted token file at {Path}, starting fresh", _tokenFilePath);
        } finally {
            _fileLock.Release();
        }

        if (needsPersist) {
            _ = PersistAsync();
        }
        _ = CultureInfo.InvariantCulture;
    }
}
