using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Catalog;

/// <summary>
/// Fetches the instance's OpenAPI spec (or reads <c>HALOPSA_SPEC_FILE</c>), builds the catalog and caches the built
/// catalog by spec hash. A cached catalog younger than the TTL is used without fetching; after the TTL the spec is
/// fetched again and only rebuilt if its hash changed.
/// </summary>
internal sealed class ApiCatalogLoader {
    internal const string SpecPath = "/api/swagger/v2/swagger.json";
    internal const long MaxSpecBytes = 64L * 1024 * 1024;

    private readonly ApiCatalogService _service;
    private readonly ApiCatalogOverlay _overlay;
    private readonly Func<IApiCatalogCache?> _cacheFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _instanceUrl;
    private readonly ApiCatalogOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private IApiCatalogCache? _cache;
    private bool _cacheResolved;

    internal ApiCatalogLoader(
        ApiCatalogService service,
        ApiCatalogOverlay overlay,
        Func<IApiCatalogCache?> cacheFactory,
        IHttpClientFactory httpClientFactory,
        string instanceUrl,
        ApiCatalogOptions options,
        ILogger<ApiCatalogLoader> logger,
        TimeProvider? timeProvider = null) {
        _service = service;
        _overlay = overlay;
        _cacheFactory = cacheFactory;
        _httpClientFactory = httpClientFactory;
        _instanceUrl = instanceUrl;
        _options = options;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Loads or refreshes the catalog. Never throws except on cancellation; returns the delay until the next refresh.</summary>
    internal async Task<TimeSpan> RefreshAsync(CancellationToken cancellationToken) {
        var started = Stopwatch.GetTimestamp();
        var cache = ResolveCache();
        try {
            if (_options.SpecFile is null && cache is not null) {
                var latest = await CacheCallAsync(() => cache.GetLatestAsync(cancellationToken)).ConfigureAwait(false);
                if (latest is not null) {
                    if (_service.Catalog?.Data.SpecHash != latest.SpecHash &&
                        await LoadCachedAsync(cache, latest.SpecHash, cancellationToken).ConfigureAwait(false) is { } fromCache) {
                        _service.SetLoaded(fromCache, "cache", cache.Backend, latest.FetchedAt, _time.GetUtcNow());
                        LogLoaded(fromCache, "cache", started);
                    }
                    var age = _time.GetUtcNow() - latest.FetchedAt;
                    if (_service.Catalog?.Data.SpecHash == latest.SpecHash && age >= TimeSpan.Zero && age < _options.Ttl) {
                        return _options.Ttl - age;
                    }
                }
            }

            var source = _options.SpecFile is null ? "remote" : "file";
            var spec = _options.SpecFile is { } file
                ? await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false)
                : await FetchAsync(cancellationToken).ConfigureAwait(false);
            var hash = ApiCatalogBuilder.Hash(spec);
            var fetchedAt = _time.GetUtcNow();

            ApiCatalog? catalog = null;
            var cached = false;
            if (_service.Catalog is { } current && IsCurrent(current.Data, hash)) {
                catalog = current;
            } else if (cache is not null) {
                catalog = await LoadCachedAsync(cache, hash, cancellationToken).ConfigureAwait(false);
                cached = catalog is not null;
            }
            catalog ??= new ApiCatalog(new ApiCatalogBuilder(_overlay, _instanceUrl).Build(spec, fetchedAt), _overlay.CommonFields);
            var compressed = cache is null || cached ? null : ApiCatalogSerializer.Compress(catalog.Data);

            _service.SetLoaded(catalog, source, cache?.Backend, fetchedAt, _time.GetUtcNow());
            LogLoaded(catalog, source, started);
            if (cache is not null) {
                var pointer = new ApiCatalogPointer { SpecHash = hash, FetchedAt = fetchedAt, Source = source };
                await CacheCallAsync(async () => {
                    await cache.SetAsync(pointer, compressed, cancellationToken).ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(false);
            }
            return _options.Ttl;
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            var reason = Reason(ex);
            _service.SetFailed(reason);
            _logger.LogWarning(
                "HaloPSA API catalog {State}: {Reason}. Retrying in {RetryMinutes} min; other tools are unaffected",
                _service.IsAvailable ? "refresh failed, keeping the previous catalog" : "unavailable",
                reason, (int)_options.RetryAfterFailure.TotalMinutes);
            return _options.RetryAfterFailure;
        }
    }

    private bool IsCurrent(ApiCatalogData data, string hash) =>
        data.SpecHash == hash && data.OverlayHash == _overlay.Hash && data.FormatVersion == ApiCatalogData.CurrentFormatVersion;

    private async Task<ApiCatalog?> LoadCachedAsync(IApiCatalogCache cache, string hash, CancellationToken cancellationToken) {
        var bytes = await CacheCallAsync(() => cache.GetAsync(hash, cancellationToken)).ConfigureAwait(false);
        if (bytes is null) {
            return null;
        }
        try {
            var data = ApiCatalogSerializer.Decompress(bytes);
            return data is not null && IsCurrent(data, hash) ? new ApiCatalog(data, _overlay.CommonFields) : null;
        } catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException) {
            _logger.LogDebug("Cached HaloPSA API catalog unreadable; rebuilding | error={Error}", ex.GetType().Name);
            return null;
        }
    }

    private async Task<byte[]> FetchAsync(CancellationToken cancellationToken) {
        if (!Uri.TryCreate(_instanceUrl.TrimEnd('/') + SpecPath, UriKind.Absolute, out var url)) {
            throw new ApiCatalogLoadException("HALOPSA_URL is not an absolute URL");
        }
        var client = _httpClientFactory.CreateClient("halopsa");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) {
            throw new ApiCatalogLoadException($"spec request returned HTTP {(int)response.StatusCode}");
        }
        if (response.Content.Headers.ContentLength > MaxSpecBytes) {
            throw new ApiCatalogLoadException("spec is larger than the limit");
        }
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false)) {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0) {
                if (buffer.Length + read > MaxSpecBytes) {
                    throw new ApiCatalogLoadException("spec is larger than the limit");
                }
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            return buffer.ToArray();
        }
    }

    private IApiCatalogCache? ResolveCache() {
        if (_cacheResolved) {
            return _cache;
        }
        _cacheResolved = true;
        try {
            _cache = _cacheFactory();
        } catch (Exception ex) {
            _logger.LogWarning("HaloPSA API catalog cache unavailable; catalogs are rebuilt on every start | error={Error}",
                ex.GetType().Name);
        }
        return _cache;
    }

    private async Task<T?> CacheCallAsync<T>(Func<Task<T?>> call) {
        try {
            return await call().ConfigureAwait(false);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.LogWarning("HaloPSA API catalog cache call failed; continuing without it | error={Error}", ex.GetType().Name);
            return default;
        }
    }

    private void LogLoaded(ApiCatalog catalog, string source, long started) =>
        _logger.LogInformation(
            "HaloPSA API catalog loaded | operations={Operations} source={Source} hash={Hash} version={Version} elapsedMs={ElapsedMs}",
            catalog.Operations.Count, source, catalog.Data.SpecHash[..12], catalog.Data.ApiVersion ?? "unknown",
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

    // Exception messages can carry the instance host, so only fixed text reaches logs and status.
    private static string Reason(Exception ex) => ex switch {
        ApiCatalogLoadException e => e.Message,
        HttpRequestException e => $"network error ({e.HttpRequestError})",
        TaskCanceledException or TimeoutException => "spec request timed out",
        JsonException => "spec is not a valid OpenAPI JSON document",
        FileNotFoundException or DirectoryNotFoundException => "HALOPSA_SPEC_FILE not found",
        IOException or UnauthorizedAccessException => "HALOPSA_SPEC_FILE unreadable",
        _ => ex.GetType().Name
    };
}

internal sealed class ApiCatalogLoadException : Exception {
    public ApiCatalogLoadException() {
    }

    public ApiCatalogLoadException(string message) : base(message) {
    }

    public ApiCatalogLoadException(string message, Exception innerException) : base(message, innerException) {
    }
}

internal sealed class ApiCatalogHostedService : BackgroundService {
    private readonly ApiCatalogLoader _loader;
    private readonly ApiCatalogService _service;
    private readonly ApiCatalogOptions _options;
    private readonly TimeProvider _time;

    public ApiCatalogHostedService(ApiCatalogLoader loader, ApiCatalogService service, ApiCatalogOptions options, TimeProvider? timeProvider = null) {
        _loader = loader;
        _service = service;
        _options = options;
        _time = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!_options.Enabled) {
            _service.SetDisabled();
            return;
        }
        await Task.Yield();
        try {
            while (!stoppingToken.IsCancellationRequested) {
                var delay = await _loader.RefreshAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(delay, _time, stoppingToken).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            return;
        }
    }
}
