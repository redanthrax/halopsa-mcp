using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.Patterns;

/// <summary>
/// Dedicated HaloPSA API-only service client for pattern learning and private note posting.
/// Keeps client-credentials tokens in process memory only — never touches the per-user token store.
/// </summary>
internal sealed class PatternHalo : IDisposable {
    private const string Scopes = "read:tickets edit:tickets read:customers";
    private static readonly TimeSpan RenewBeforeExpiry = TimeSpan.FromMinutes(2);

    private readonly HaloPsaConfig _baseConfig;
    private readonly PatternOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly HaloPsaReadCache? _readCache;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _token;
    private DateTimeOffset _renewAt;
    private int? _serviceAgentId;

    public PatternHalo(
        HaloPsaConfig baseConfig,
        PatternOptions options,
        IHttpClientFactory httpClientFactory,
        ILoggerFactory loggerFactory,
        HaloPsaReadCache? readCache,
        TimeProvider clock) {
        _baseConfig = baseConfig;
        _options = options;
        _httpClientFactory = httpClientFactory;
        _loggerFactory = loggerFactory;
        _readCache = readCache;
        _clock = clock;
        _serviceAgentId = options.AgentId;
    }

    public string Tenant => HaloPsaReadCache.TenantKey(_baseConfig);

    public async Task<T> RunAsync<T>(Func<HaloPsaClient, Task<T>> call, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(call);
        var token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
        try {
            return await call(CreateClient(token)).ConfigureAwait(false);
        } catch (HaloPsaApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) {
            Interlocked.CompareExchange(ref _token, null, token);
            token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
            return await call(CreateClient(token)).ConfigureAwait(false);
        }
    }

    public async Task<JsonElement?> GetTicketAsync(int ticketId, CancellationToken cancellationToken) {
        try {
            var ticket = await RunAsync(
                c => c.GetAsync<JsonElement>($"/api/Tickets/{ticketId}", new Dictionary<string, string> { ["includedetails"] = "true" }, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            return HaloPsaJson.Int(ticket, "id") is > 0 ? ticket : null;
        } catch (HaloPsaApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) {
            return null;
        }
    }

    public async Task<IReadOnlyList<JsonElement>> GetActionsAsync(int ticketId, int count, CancellationToken cancellationToken) {
        var data = await RunAsync(c => c.GetAsync<JsonElement>("/api/Actions", new Dictionary<string, string> {
            ["ticket_id"] = ticketId.ToString(CultureInfo.InvariantCulture),
            ["count"] = Math.Clamp(count, 1, 100).ToString(CultureInfo.InvariantCulture)
        }, cancellationToken), cancellationToken).ConfigureAwait(false);
        return HaloPsaJson.Rows(data);
    }

    public async Task<IReadOnlyList<JsonElement>> ListClosedTicketsAsync(
        int limit, int daysBack, int? clientId, string? team, CancellationToken cancellationToken) {
        var since = _clock.GetUtcNow().AddDays(-Math.Clamp(daysBack, 1, 365)).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var query = new Dictionary<string, string> {
            ["closed_only"] = "true",
            ["order"] = "dateclosed",
            ["orderdesc"] = "true",
            ["datesearch"] = "dateclosed",
            ["startdate"] = since
        };
        if (clientId is > 0 and var cid) {
            query["client_id"] = cid.ToString(CultureInfo.InvariantCulture);
        }
        if (!string.IsNullOrWhiteSpace(team)) {
            query["team"] = team.Trim();
        }
        var page = await RunAsync(
            c => HaloPsaPaging.FetchAsync(c, HaloPsaCacheTier.List, "/api/Tickets", query, Math.Clamp(limit, 1, 100), [], cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return page.Rows;
    }

    public async Task<int?> PostPrivateNoteAsync(int ticketId, string noteHtml, CancellationToken cancellationToken) {
        return await RunAsync(async client => {
            var result = await AddActionCommandHandler.ApplyAsync(client, new AddActionCommand(
                TicketId: ticketId,
                OutcomeId: _options.NoteOutcomeId,
                Note: noteHtml,
                NewStatusId: null,
                HiddenFromUser: true,
                SendEmail: false), cancellationToken).ConfigureAwait(false);
            return HaloPsaJson.First(result.Data) is { } action ? HaloPsaJson.Int(action, "id") : null;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int?> ServiceAgentIdAsync(CancellationToken cancellationToken) {
        if (_serviceAgentId is { } known) {
            return known;
        }
        try {
            var me = await RunAsync(c => c.GetAsync<JsonElement>("/api/Agent/me", null, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (HaloPsaJson.Int(me, "id") is > 0 and var id) {
                _serviceAgentId = id;
            }
        } catch (HaloPsaApiException) {
            // Best-effort; null disables self-event filtering only if /Agent/me is unavailable.
        }
        return _serviceAgentId;
    }

    private async Task<string> GetTokenAsync(CancellationToken cancellationToken) {
        if (Volatile.Read(ref _token) is { } cached && _clock.GetUtcNow() < _renewAt) {
            return cached;
        }
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            if (_token is { } fresh && _clock.GetUtcNow() < _renewAt) {
                return fresh;
            }
            var url = $"{_baseConfig.Url.TrimEnd('/')}/auth/token?tenant={Uri.EscapeDataString(_baseConfig.GetTenant())}";
            using var request = new HttpRequestMessage(HttpMethod.Post, url) {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = _options.ClientId,
                    ["client_secret"] = _options.ClientSecret,
                    ["scope"] = Scopes
                })
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _httpClientFactory.CreateClient("halopsa")
                .SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) {
                throw new HaloPsaApiException($"Pattern service client-credentials token request failed ({(int)response.StatusCode}).", response.StatusCode);
            }
            var body = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken).ConfigureAwait(false);
            if (body is not { AccessToken.Length: > 0 }) {
                throw new HaloPsaApiException("HaloPSA returned an empty access token for pattern learning.");
            }
            var lifetime = TimeSpan.FromSeconds(Math.Max(1, body.ExpiresIn));
            _renewAt = _clock.GetUtcNow() + (lifetime > RenewBeforeExpiry * 2 ? lifetime - RenewBeforeExpiry : lifetime / 2);
            Volatile.Write(ref _token, body.AccessToken);
            return body.AccessToken;
        } finally {
            _lock.Release();
        }
    }

    private HaloPsaClient CreateClient(string token) => new(
        new HaloPsaConfig {
            Url = _baseConfig.Url,
            ClientId = _options.ClientId,
            DirectToken = token
        },
        _httpClientFactory.CreateClient("halopsa"),
        tokenRefresher: null,
        sessionLockKey: null,
        sessionId: null,
        logger: _loggerFactory.CreateLogger<HaloPsaClient>(),
        readCache: _readCache);

    public void Dispose() => _lock.Dispose();

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
