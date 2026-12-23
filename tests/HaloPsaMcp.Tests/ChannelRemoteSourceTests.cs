using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Web;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Channel;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Hosting;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Authentication;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class ChannelRemoteSourceTests : IAsyncLifetime {
    private const string WebhookSecret = "webhook-test-secret";
    private const string ChannelRedirect = "http://127.0.0.1:3335/callback";

    private static readonly string[] HttpRoutes = [
        "/.well-known/mcp/schema",
        "/.well-known/oauth-authorization-server",
        "/.well-known/oauth-authorization-server/{*resourcePath}",
        "/.well-known/oauth-protected-resource",
        "/.well-known/oauth-protected-resource/{*resourcePath}",
        "/assets/{name}",
        "/authorize",
        "/callback",
        "/health",
        "/login",
        "/mcp/",
        "/ready",
        "/register",
        "/token",
        "/webhooks/halopsa"
    ];

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-channel-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;
    private readonly ManualTimeProvider _clock = new();
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync() {
        Directory.CreateDirectory(_tempDir);
        SetEnv("HALOPSA_API_CATALOG", "off");
        SetEnv("HALOPSA_TOKEN_STORE_BACKEND", null);
        SetEnv("HALOPSA_CACHE", null);
        SetEnv("HALOPSA_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", ChannelRedirect);
        SetEnv("HALOPSA_WEBHOOK_SECRET", WebhookSecret);
        SetEnv("MCP_METRICS_ENABLED", null);
        foreach (var name in new[] { "MCP_TOOLSETS", "MCP_ENABLED_TOOLS", "HALOPSA_READ_ONLY", "HALOPSA_WEBHOOK_USERNAME" }) {
            SetEnv(name, null);
        }

        var halo = new StubHttpHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound) };
        _app = HttpHost.Build([], new AppConfig {
            AuthBaseUrl = "http://localhost",
            PublicBaseUrl = "http://localhost",
            HttpPort = 3000,
            HaloPsa = new HaloPsaSettings {
                Url = "https://tenant.halopsa.example", ClientId = "halo-client", TokenStorePath = Path.Combine(_tempDir, "tokens.json")
            }
        }, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(halo)));
            builder.Services.AddSingleton<TimeProvider>(_clock);
        });
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    public async Task DisposeAsync() {
        _http.Dispose();
        await _app.DisposeAsync();
        foreach (var (name, value) in _priorEnv) {
            Environment.SetEnvironmentVariable(name, value);
        }
        TokenStoreRuntime.DisableDefaultFallback = _priorFallback;
        McpRuntime.HostMode = _priorMode;
        if (Directory.Exists(_tempDir)) {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private void SetEnv(string name, string? value) {
        _priorEnv.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    private ChannelOptions Options() => new() { ServerUrl = new Uri("http://localhost/mcp"), DataDir = Path.Combine(_tempDir, "channel") };

    private async Task DeliverAsync(string json) {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/halopsa") {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("halopsa-mcp:" + WebhookSecret)));
        using var response = await _http.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task The_channel_lists_new_events_through_the_servers_mcp_endpoint_with_its_bearer() {
        var session = await _app.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
            "halo_access", "halo_refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());
        using var cache = new ChannelTokenCache(Path.Combine(_tempDir, "channel"));
        await cache.StoreTokensAsync(new TokenContainer {
            TokenType = "Bearer", AccessToken = session.AccessToken, ExpiresIn = 3600, ObtainedAt = DateTimeOffset.UtcNow
        }, CancellationToken.None);
        var since = _clock.GetUtcNow().AddMinutes(-1);
        await DeliverAsync(EventInboxContract.Delivery("chan-1"));
        _clock.Advance(TimeSpan.FromSeconds(1));
        await DeliverAsync(EventInboxContract.Delivery("chan-2", "client updated", 70, """{"ticket_id":[11]}"""));
        var authorizeCalls = 0;
        await using var source = new RemoteChannelEventSource(Options(), cache, (_, _) => {
            authorizeCalls++;
            return Task.FromResult<AuthorizationResult?>(null);
        }, NullLoggerFactory.Instance, _http);

        var page = await source.ListNewAsync(since, 50, CancellationToken.None);

        Assert.Equal(0, authorizeCalls);
        Assert.Equal(["ticket", "client"], page.Events.Select(e => e.RecordType));
        Assert.Equal(24211, page.Events[0].RecordId);
        Assert.Equal("Ticket Updated by Agent", page.Events[0].Event);
        Assert.Equal([11], page.Events[1].RelatedTicketIds);
        var content = string.Concat(page.Events.Select(e => ChannelNotifications.Build(e).Content));
        Assert.DoesNotContain(EventInboxContract.ContentMarker, content, StringComparison.Ordinal);
        Assert.DoesNotContain("MESSAGE-MARKER", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_sign_in_the_channel_uses_the_servers_own_oauth_flow_with_a_loopback_redirect() {
        using var cache = new ChannelTokenCache(Path.Combine(_tempDir, "channel"));
        AuthorizationCallbackContext? seen = null;
        await using var source = new RemoteChannelEventSource(Options(), cache, (context, _) => {
            seen = context;
            return Task.FromResult<AuthorizationResult?>(null);
        }, NullLoggerFactory.Instance, _http);

        await Assert.ThrowsAsync<ChannelSourceException>(() => source.ListNewAsync(DateTimeOffset.UtcNow, 50, CancellationToken.None));

        Assert.NotNull(seen);
        Assert.Equal("/authorize", seen.AuthorizationUri.AbsolutePath);
        Assert.Equal("localhost", seen.AuthorizationUri.Host);
        Assert.Equal(new Uri(ChannelRedirect), seen.RedirectUri);
        var query = HttpUtility.ParseQueryString(seen.AuthorizationUri.Query);
        Assert.Equal(ChannelRedirect, query["redirect_uri"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(query["client_id"]));
    }

    [Fact]
    public void The_channel_adds_no_server_endpoint() {
        var routes = _app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => "/" + (e.RoutePattern.RawText ?? "").TrimStart('/'))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.Equal(HttpRoutes, routes);
        Assert.DoesNotContain(routes, r => r.Contains("channel", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Tokens_are_encrypted_at_rest_and_round_trip() {
        var dir = Path.Combine(_tempDir, "channel");
        using (var cache = new ChannelTokenCache(dir)) {
            await cache.StoreTokensAsync(new TokenContainer {
                TokenType = "Bearer", AccessToken = "mcp_secret_access", RefreshToken = "mcr_secret_refresh", ExpiresIn = 3600,
                ObtainedAt = DateTimeOffset.UtcNow, ClientId = "client-1"
            }, CancellationToken.None);
        }

        Assert.DoesNotContain("mcp_secret_access", await File.ReadAllTextAsync(Path.Combine(dir, "tokens.bin")), StringComparison.Ordinal);
        using var reopened = new ChannelTokenCache(dir);
        var tokens = await reopened.GetTokensAsync(CancellationToken.None);
        Assert.Equal("mcp_secret_access", tokens?.AccessToken);
        Assert.Equal("mcr_secret_refresh", tokens?.RefreshToken);
        Assert.Equal("client-1", tokens?.ClientId);
    }
}
