using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.Triggers;

/// <summary>
/// Reads fresh HaloPSA tickets using the server's API-only service credentials so event triggers
/// with <see cref="TriggerConditions"/> evaluate against authoritative HaloPSA state rather than
/// untrusted webhook payloads. Never touches the per-user token store.
/// </summary>
internal sealed class TriggerTicketReader : IDisposable {
    private const string ReadTicketScope = "read:tickets";
    private static readonly TimeSpan RenewBeforeExpiry = TimeSpan.FromMinutes(2);

    private readonly HaloPsaConfig _haloConfig;
    private readonly TriggerOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _token;
    private DateTimeOffset _renewAt;

    public TriggerTicketReader(
        HaloPsaConfig haloConfig,
        TriggerOptions options,
        IHttpClientFactory httpClientFactory,
        TimeProvider clock) {
        _haloConfig = haloConfig;
        _options = options;
        _httpClientFactory = httpClientFactory;
        _clock = clock;
    }

    internal bool HasCredentials =>
        !string.IsNullOrEmpty(_options.HaloClientId) && !string.IsNullOrEmpty(_options.HaloClientSecret);

    internal async Task<JsonElement?> GetTicketAsync(int ticketId, CancellationToken cancellationToken) {
        if (!HasCredentials || ticketId <= 0) {
            return null;
        }
        var token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
        var (status, ticket) = await FetchTicketAsync(ticketId, token, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.Unauthorized) {
            Interlocked.CompareExchange(ref _token, null, token);
            token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
            (_, ticket) = await FetchTicketAsync(ticketId, token, cancellationToken).ConfigureAwait(false);
        }
        return ticket;
    }

    private async Task<(HttpStatusCode Status, JsonElement? Ticket)> FetchTicketAsync(
        int ticketId, string token, CancellationToken cancellationToken) {
        var url = $"{_haloConfig.Url.TrimEnd('/')}/api/Tickets/{ticketId}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _httpClientFactory.CreateClient("halopsa")
            .SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) {
            return (response.StatusCode, null);
        }
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false)) {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement.Clone();
            return (response.StatusCode, HaloPsaJson.Int(root, "id") is > 0 ? root : null);
        }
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
            var url = $"{_haloConfig.Url.TrimEnd('/')}/auth/token?tenant={Uri.EscapeDataString(_haloConfig.GetTenant())}";
            using var request = new HttpRequestMessage(HttpMethod.Post, url) {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = _options.HaloClientId!,
                    ["client_secret"] = _options.HaloClientSecret!,
                    ["scope"] = ReadTicketScope
                })
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _httpClientFactory.CreateClient("halopsa")
                .SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken).ConfigureAwait(false);
            if (body is not { AccessToken.Length: > 0 }) {
                throw new InvalidOperationException("HaloPSA returned an empty access token.");
            }
            var lifetime = TimeSpan.FromSeconds(Math.Max(1, body.ExpiresIn));
            _renewAt = _clock.GetUtcNow() + (lifetime > RenewBeforeExpiry * 2 ? lifetime - RenewBeforeExpiry : lifetime / 2);
            Volatile.Write(ref _token, body.AccessToken);
            return body.AccessToken;
        } finally {
            _lock.Release();
        }
    }

    public void Dispose() => _lock.Dispose();

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
