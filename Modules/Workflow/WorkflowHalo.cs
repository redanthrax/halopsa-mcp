using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.Workflow;

/// <summary>Client-credentials token kept in process memory only, never in the per-user token store.</summary>
internal sealed class WorkflowTokenProvider : IDisposable {
    internal const string BaseScopes = "read:tickets edit:tickets read:customers read:assets";
    internal const string KnowledgeScope = "read:knowledge";
    private static readonly TimeSpan RenewBeforeExpiry = TimeSpan.FromMinutes(2);

    private readonly HaloPsaConfig _halo;
    private readonly WorkflowOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _token;
    private DateTimeOffset _renewAt;

    public WorkflowTokenProvider(
        HaloPsaConfig halo, WorkflowOptions options, IHttpClientFactory httpClientFactory, TimeProvider clock, ILogger<WorkflowTokenProvider> logger) {
        _halo = halo;
        _options = options;
        _httpClientFactory = httpClientFactory;
        _clock = clock;
        _logger = logger;
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken) {
        if (Volatile.Read(ref _token) is { } cached && _clock.GetUtcNow() < _renewAt) {
            return cached;
        }
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            if (_token is { } fresh && _clock.GetUtcNow() < _renewAt) {
                return fresh;
            }
            var (token, expiresIn) = await RequestAsync(cancellationToken).ConfigureAwait(false);
            var lifetime = TimeSpan.FromSeconds(Math.Max(1, expiresIn));
            _renewAt = _clock.GetUtcNow() + (lifetime > RenewBeforeExpiry * 2 ? lifetime - RenewBeforeExpiry : lifetime / 2);
            Volatile.Write(ref _token, token);
            return token;
        } finally {
            _lock.Release();
        }
    }

    public void Forget(string token) => Interlocked.CompareExchange(ref _token, null, token);

    internal static string ScopesFor(WorkflowOptions options) =>
        options.Rules.Any(r => r.Enabled && r.AllowedTools.Any(t => WorkflowTools.KbTools.Contains(t, StringComparer.Ordinal)))
            ? BaseScopes + " " + KnowledgeScope
            : BaseScopes;

    private async Task<(string Token, int ExpiresIn)> RequestAsync(CancellationToken cancellationToken) {
        var url = $"{_halo.Url.TrimEnd('/')}/auth/token?tenant={Uri.EscapeDataString(_halo.GetTenant())}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url) {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _options.ClientId,
                ["client_secret"] = _options.ClientSecret,
                ["scope"] = ScopesFor(_options)
            })
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _httpClientFactory.CreateClient("halopsa").SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) {
            _logger.WorkflowTokenFailed((int)response.StatusCode);
            throw new HaloPsaApiException($"The workflow's HaloPSA client-credentials token request failed ({(int)response.StatusCode}).", response.StatusCode);
        }
        var body = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken).ConfigureAwait(false);
        return body is { AccessToken.Length: > 0 } ok
            ? (ok.AccessToken, ok.ExpiresIn)
            : throw new HaloPsaApiException("HaloPSA returned no access token for the workflow's client credentials.");
    }

    public void Dispose() => _lock.Dispose();

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

/// <summary>HaloPSA clients that act as the workflow's API-only agent. Ticket/action reads skip the cache; reference lookups use the reference cache tier.</summary>
internal sealed class WorkflowHalo {
    internal const string ReferenceSessionId = "workflow-service:reference";
    private readonly HaloPsaConfig _baseConfig;
    private readonly WorkflowTokenProvider _tokens;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly HaloPsaReadCache? _readCache;
    private readonly WorkflowOptions _options;
    private int? _serviceAgentId;

    public WorkflowHalo(
        HaloPsaConfig baseConfig, WorkflowOptions options, WorkflowTokenProvider tokens, IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory, HaloPsaReadCache? readCache) {
        _baseConfig = baseConfig;
        _options = options;
        _tokens = tokens;
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _readCache = readCache;
        _serviceAgentId = options.AgentId;
    }

    public string Tenant => HaloPsaReadCache.TenantKey(_baseConfig);

    public Task<T> RunAsync<T>(Func<HaloPsaClient, Task<T>> call, CancellationToken cancellationToken) =>
        RunWithSessionAsync(call, sessionId: null, cancellationToken);

    /// <summary>Runs a read against HaloPSA's static reference lists using the shared reference cache tier.</summary>
    public Task<T> RunReferenceAsync<T>(Func<HaloPsaClient, Task<T>> call, CancellationToken cancellationToken) =>
        RunWithSessionAsync(call, ReferenceSessionId, cancellationToken);

    private async Task<T> RunWithSessionAsync<T>(Func<HaloPsaClient, Task<T>> call, string? sessionId, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(call);
        var token = await _tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false);
        try {
            return await call(Client(token, sessionId)).ConfigureAwait(false);
        } catch (HaloPsaApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) {
            _tokens.Forget(token);
            return await call(Client(await _tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false), sessionId)).ConfigureAwait(false);
        }
    }

    public Task<JsonElement> GetAsync(string endpoint, Dictionary<string, string>? query, CancellationToken cancellationToken) =>
        RunAsync(c => c.GetAsync<JsonElement>(endpoint, query, cancellationToken), cancellationToken);

    public async Task<JsonElement?> TicketAsync(int ticketId, CancellationToken cancellationToken) {
        try {
            var ticket = await GetAsync($"/api/Tickets/{ticketId}", null, cancellationToken).ConfigureAwait(false);
            return HaloPsaJson.Int(ticket, "id") is > 0 ? ticket : null;
        } catch (HaloPsaApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) {
            return null;
        }
    }

    /// <summary>Null when unknown; callers then refuse note approvals rather than risk treating the worker's own notes as replies.</summary>
    public async Task<int?> ServiceAgentIdAsync(CancellationToken cancellationToken) {
        if (_serviceAgentId is { } known) {
            return known;
        }
        try {
            var me = await GetAsync("/api/Agent/me", null, cancellationToken).ConfigureAwait(false);
            if (HaloPsaJson.Int(me, "id") is > 0 and var id) {
                _serviceAgentId = id;
            }
        } catch (HaloPsaApiException ex) {
            _loggerFactory.CreateLogger<WorkflowHalo>().WorkflowAgentLookupFailed(ex.StatusCode is { } s ? (int)s : 0);
        }
        return _serviceAgentId;
    }

    private HaloPsaClient Client(string token, string? sessionId) => new(
        new HaloPsaConfig {
            Url = _baseConfig.Url,
            ClientId = _options.ClientId,
            DirectToken = token
        },
        _httpClientFactory.CreateClient("halopsa"),
        tokenRefresher: null,
        sessionLockKey: null,
        sessionId: sessionId,
        logger: _loggerFactory.CreateLogger<HaloPsaClient>(),
        readCache: _readCache);
}
