using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.Common;

using HaloPsaMcp.Modules.Common.Security;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

public class HaloPsaClient {
    private readonly HaloPsaConfig _config;
    private readonly HttpClient _httpClient;
    private readonly HaloPsaTokenRefresher? _tokenRefresher;
    private readonly string? _sessionLockKey;
    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(8);
    private readonly string? _sessionId;
    private readonly ILogger<HaloPsaClient>? _logger;
    private readonly HaloPsaReadCache? _readCache;

    public HaloPsaClient(
        HaloPsaConfig config,
        HttpClient httpClient,
        HaloPsaTokenRefresher? tokenRefresher,
        string? sessionLockKey = null,
        string? sessionId = null,
        ILogger<HaloPsaClient>? logger = null,
        HaloPsaReadCache? readCache = null) {
        _config = config;
        _httpClient = httpClient;
        _tokenRefresher = tokenRefresher;
        _sessionLockKey = sessionLockKey;
        _sessionId = sessionId;
        _logger = logger;
        _readCache = readCache;
    }

    private string CacheTenant => HaloPsaReadCache.TenantKey(_config);

    internal string? SessionId => _sessionId;

    internal Task<T> GetCachedAsync<T>(
        HaloPsaCacheTier tier, string endpoint, Dictionary<string, string>? queryParams,
        IReadOnlyCollection<string>? tags, CancellationToken cancellationToken) =>
        CachedAsync(tier, "GET " + endpoint, HaloPsaReadCache.CanonicalQuery(queryParams), tags,
            ct => GetAsync<T>(endpoint, queryParams, ct), cancellationToken);

    internal Task<T> CachedAsync<T>(
        HaloPsaCacheTier tier, string operation, string keyMaterial, IReadOnlyCollection<string>? tags,
        Func<CancellationToken, Task<T>> fetch, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(fetch);
        return _readCache is null
            ? fetch(cancellationToken)
            : _readCache.GetOrFetchAsync(CacheTenant, _sessionId, tier, operation, keyMaterial, tags ?? [], fetch, cancellationToken);
    }

    internal Task InvalidateCacheAsync(IEnumerable<string> tags, CancellationToken cancellationToken) =>
        _readCache?.InvalidateAsync(CacheTenant, tags, cancellationToken) ?? Task.CompletedTask;

    internal Task InvalidateCacheAfterUntypedWriteAsync(CancellationToken cancellationToken) =>
        _readCache?.InvalidateAfterUntypedWriteAsync(CacheTenant, _sessionId, cancellationToken) ?? Task.CompletedTask;

    internal Task<bool> ClearSessionCacheAsync(CancellationToken cancellationToken) =>
        _readCache?.ClearSessionAsync(CacheTenant, _sessionId, cancellationToken) ?? Task.FromResult(false);

    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default) {
        if (string.IsNullOrEmpty(_config.DirectToken)) {
            throw new InvalidOperationException(
                "No user token available. Complete the OAuth flow before calling HaloPSA APIs.");
        }
        if (_tokenRefresher is not null &&
            !string.IsNullOrEmpty(_config.DirectRefreshToken) &&
            _config.DirectTokenExpiresAt.HasValue &&
            HaloPsaTokenRefresher.NeedsRefresh(_config.DirectTokenExpiresAt.Value)) {
            var lockKey = _sessionLockKey ?? _sessionId ?? _config.DirectRefreshToken!;
            var refreshed = await _tokenRefresher.EnsureFreshAsync(
                lockKey,
                _sessionId,
                _config.DirectToken,
                _config.DirectRefreshToken,
                _config.DirectTokenExpiresAt.Value,
                _config.OnTokenRefreshed,
                cancellationToken).ConfigureAwait(false);
            _config.DirectToken = refreshed.AccessToken;
            _config.DirectRefreshToken = refreshed.RefreshToken;
            _config.DirectTokenExpiresAt = refreshed.ExpiresAt;
        }
        return _config.DirectToken;
    }

    /// <summary>
    /// Probe an endpoint with a HEAD-equivalent GET (top=1) and return the HTTP status without throwing.
    /// Used by capability discovery to see which scopes the current token actually has.
    /// </summary>
    public Task<int> ProbeAsync(string endpoint, CancellationToken cancellationToken = default) =>
        ProbeAsync(endpoint, DefaultProbeTimeout, cancellationToken);

    internal async Task<int> ProbeAsync(string endpoint, TimeSpan timeout, CancellationToken cancellationToken) {
        try {
            var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            var url = BuildUrl(endpoint, new Dictionary<string, string> {
                ["count"] = "1", ["pageinate"] = "true", ["page_no"] = "1", ["page_size"] = "1"
            });
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            return (int)response.StatusCode;
        } catch (TaskCanceledException) {
            return 408;
        } catch (HttpRequestException) {
            return 0;
        } catch (InvalidOperationException) {
            return 0;
        }
    }

    /// <summary>
    /// Probe a POST endpoint with a minimal body to detect write-scope grants (e.g. edit:reporting).
    /// HaloPSA distinguishes read vs edit scopes — read:reporting allows GET /api/Report,
    /// edit:reporting is required to POST /api/Report/run.
    /// </summary>
    public Task<int> ProbePostAsync(string endpoint, object body, CancellationToken cancellationToken = default) =>
        ProbePostAsync(endpoint, body, DefaultProbeTimeout, cancellationToken);

    internal Task<int> ProbeSqlAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        ProbePostAsync("/api/Report", new object[] { new { _loadreportonly = true, sql = "SELECT 1 WHERE 1=0" } }, timeout, cancellationToken);

    private async Task<int> ProbePostAsync(string endpoint, object body, TimeSpan timeout, CancellationToken cancellationToken) {
        try {
            var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
            var url = BuildUrl(endpoint, null);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            var response = await _httpClient.SendAsync(request, cts.Token).ConfigureAwait(false);
            return (int)response.StatusCode;
        } catch (TaskCanceledException) {
            return 408;
        } catch (HttpRequestException) {
            return 0;
        } catch (InvalidOperationException) {
            return 0;
        }
    }

    public async Task<T> GetAsync<T>(string endpoint, Dictionary<string, string>? queryParams = null, CancellationToken cancellationToken = default) {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var url = BuildUrl(endpoint, queryParams);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        _logger?.HaloPsaRequest("GET", LogValue.Path(endpoint));

        var sw = Stopwatch.StartNew();
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseBytes = await LogAndReadResponseAsync("GET", endpoint, response, sw, cancellationToken: cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Deserialize<T>(responseBytes)
            ?? throw new InvalidOperationException("Invalid API response");
    }

    public async Task<T> PostAsync<T>(
        string endpoint, object body, Dictionary<string, string>? queryParams = null, CancellationToken cancellationToken = default) {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var url = BuildUrl(endpoint, queryParams);
        var bodyJson = JsonSerializer.Serialize(body);
        var bodyBytes = Encoding.UTF8.GetByteCount(bodyJson);

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        _logger?.HaloPsaRequestWithBody("POST", LogValue.Path(endpoint), bodyBytes);

        var sw = Stopwatch.StartNew();
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseBytes = await LogAndReadResponseAsync("POST", endpoint, response, sw, bodyBytes, cancellationToken: cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Deserialize<T>(responseBytes)
            ?? throw new InvalidOperationException("Invalid API response");
    }

    public async Task<T> PutAsync<T>(
        string endpoint, object body, Dictionary<string, string>? queryParams = null, CancellationToken cancellationToken = default) {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var url = BuildUrl(endpoint, queryParams);
        var bodyJson = JsonSerializer.Serialize(body);
        var bodyBytes = Encoding.UTF8.GetByteCount(bodyJson);

        using var request = new HttpRequestMessage(HttpMethod.Put, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        _logger?.HaloPsaRequestWithBody("PUT", LogValue.Path(endpoint), bodyBytes);

        var sw = Stopwatch.StartNew();
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseBytes = await LogAndReadResponseAsync("PUT", endpoint, response, sw, bodyBytes, cancellationToken: cancellationToken).ConfigureAwait(false);

        return JsonSerializer.Deserialize<T>(responseBytes)
            ?? throw new InvalidOperationException("Invalid API response");
    }

    public async Task DeleteAsync(
        string endpoint, Dictionary<string, string>? queryParams = null, CancellationToken cancellationToken = default) {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var url = BuildUrl(endpoint, queryParams);

        using var request = new HttpRequestMessage(HttpMethod.Delete, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        _logger?.HaloPsaRequest("DELETE", LogValue.Path(endpoint));

        var sw = Stopwatch.StartNew();
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        _ = await LogAndReadResponseAsync("DELETE", endpoint, response, sw, cancellationToken: cancellationToken).ConfigureAwait(false);
        // For DELETE, we don't return content, just ensure success
    }

    public async Task<QueryResult> ExecuteQueryAsync(string sql, CancellationToken cancellationToken = default) {
        var token = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        var url = BuildUrl("/api/Report", null);
        var bodyJson = JsonSerializer.Serialize(new object[] { new { _loadreportonly = true, sql } });
        var bodyBytes = Encoding.UTF8.GetByteCount(bodyJson);

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        _logger?.HaloPsaSql(bodyBytes, sql.Length, HaloPsaResponseSanitizer.SqlLogFingerprint(sql));
        _logger?.HaloPsaSqlText(sql);

        var sw = Stopwatch.StartNew();
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var rawText = await LogAndReadResponseTextAsync("POST", "/api/Report", response, sw, bodyBytes, cancellationToken: cancellationToken).ConfigureAwait(false);

        var raw = JsonSerializer.Deserialize<JsonElement>(rawText);

        var elements = new List<JsonElement>();
        if (raw.ValueKind == JsonValueKind.Array) {
            foreach (var item in raw.EnumerateArray()) {
                elements.Add(item);
            }
        } else if (raw.ValueKind == JsonValueKind.Object) {
            elements.Add(raw);
        }

        var rows = new List<Dictionary<string, object>>();
        var columns = new List<ReportColumn>();

        if (elements.Count > 0) {
            var first = elements[0];
            if (ReportLoadError(first) is { } loadError) {
                throw HaloPsaResponseSanitizer.SqlRejected(loadError);
            }
            if (first.TryGetProperty("rows", out var rowsElement) ||
                (first.TryGetProperty("report", out var report) && report.ValueKind == JsonValueKind.Object &&
                 report.TryGetProperty("rows", out rowsElement))) {
                rows = JsonSerializer.Deserialize<List<Dictionary<string, object>>>(rowsElement.GetRawText())
                    ?? new List<Dictionary<string, object>>();
            }
            if (first.TryGetProperty("available_columns", out var colsElement)) {
                columns = JsonSerializer.Deserialize<List<ReportColumn>>(colsElement.GetRawText())
                    ?? new List<ReportColumn>();
            }
        }

        _logger?.HaloPsaSqlResult(rows.Count, columns.Count, Encoding.UTF8.GetByteCount(rawText));

        return new QueryResult {
            Rows = rows,
            Count = rows.Count,
            Columns = columns
        };
    }

    private static string? ReportLoadError(JsonElement element) {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("report", out var report)) {
            return null;
        }
        if (report.ValueKind != JsonValueKind.Object || !report.TryGetProperty("loaded", out var loaded)) {
            return null;
        }
        if (loaded.ValueKind != JsonValueKind.False || !report.TryGetProperty("load_error", out var error)) {
            return null;
        }
        return error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()) ? error.GetString() : null;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private string BuildUrl(string endpoint, Dictionary<string, string>? queryParams) {
        var url = $"{_config.Url}{endpoint}";
        var query = new List<string> { $"tenant={Uri.EscapeDataString(_config.GetTenant())}" };
        if (queryParams != null) {
            query.AddRange(queryParams.Select(kvp =>
                $"{Uri.EscapeDataString(kvp.Key)}={Uri.EscapeDataString(kvp.Value)}"));
        }
        return url + "?" + string.Join("&", query);
    }

    private async Task<byte[]> LogAndReadResponseAsync(
        string method, string endpoint, HttpResponseMessage response,
        Stopwatch sw, int requestBytes = 0, CancellationToken cancellationToken = default) {
        endpoint = LogValue.Path(endpoint);

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        sw.Stop();

        if (!response.IsSuccessStatusCode) {
            HaloPsaResponseSanitizer.LogFailure(
                _logger, $"{method} {endpoint}", response.StatusCode, bytes.Length, sw.ElapsedMilliseconds,
                () => Encoding.UTF8.GetString(bytes));
            throw HaloPsaResponseSanitizer.ApiException($"{method} {endpoint}", response.StatusCode, Encoding.UTF8.GetString(bytes));
        }

        _logger?.HaloPsaResponse(method, endpoint, (int)response.StatusCode, requestBytes, bytes.Length, sw.ElapsedMilliseconds);

        return bytes;
    }

    private async Task<string> LogAndReadResponseTextAsync(
        string method, string endpoint, HttpResponseMessage response,
        Stopwatch sw, int requestBytes = 0, CancellationToken cancellationToken = default) {
        endpoint = LogValue.Path(endpoint);

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        sw.Stop();

        if (!response.IsSuccessStatusCode) {
            var bodyBytes = Encoding.UTF8.GetByteCount(text);
            HaloPsaResponseSanitizer.LogFailure(
                _logger, $"{method} {endpoint}", response.StatusCode, bodyBytes, sw.ElapsedMilliseconds, () => text);
            throw HaloPsaResponseSanitizer.ApiException($"{method} {endpoint}", response.StatusCode, text);
        }

        _logger?.HaloPsaResponse(
            method, endpoint, (int)response.StatusCode, requestBytes, Encoding.UTF8.GetByteCount(text), sw.ElapsedMilliseconds);

        return text;
    }

}
