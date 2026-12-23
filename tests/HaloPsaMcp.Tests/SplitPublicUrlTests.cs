using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Hosting;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class SplitPublicUrlTests : IAsyncLifetime {
    private const string AuthBase = "http://localhost";
    private const string PublicBase = "https://public.example.com";
    private const string RedirectUri = "https://client.example/callback";
    private const string HaloUrl = "https://tenant.halopsa.example";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-split-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private readonly AppConfig _config;
    private WebApplication? _app;
    private HttpClient _client = null!;

    public SplitPublicUrlTests() {
        _config = new AppConfig {
            AuthBaseUrl = AuthBase,
            PublicBaseUrl = PublicBase,
            HttpPort = 3000,
            HaloPsa = new HaloPsaSettings {
                Url = HaloUrl,
                ClientId = "halo-client",
                TokenStorePath = Path.Combine(_tempDir, "tokens.json")
            }
        };
    }

    public async Task InitializeAsync() {
        Directory.CreateDirectory(_tempDir);
        AppConfigRuntime.EffectivePublicBaseUrl = null;
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", RedirectUri);
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("HALOPSA_TOKEN_STORE_BACKEND", null);
        SetEnv("HALOPSA_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("HALOPSA_API_CATALOG", "off");

        var halo = new StubHttpHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound) };
        _app = HttpHost.Build([], _config, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(halo)));
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync() {
        if (_app is not null) {
            await _app.DisposeAsync();
        }
        foreach (var (name, value) in _priorEnv) {
            Environment.SetEnvironmentVariable(name, value);
        }
        TokenStoreRuntime.DisableDefaultFallback = _priorFallback;
        try {
            Directory.Delete(_tempDir, recursive: true);
        } catch (IOException) {
        }
    }

    private void SetEnv(string name, string? value) {
        _priorEnv.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    private async Task<string> RegisterClientAsync() {
        using var response = await _client.PostAsJsonAsync("/register",
            new { redirect_uris = new[] { RedirectUri }, client_name = "split-url-test" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
    }

    private async Task<HttpResponseMessage> AuthorizeAsync(string resource) {
        var clientId = await RegisterClientAsync();
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N"))))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return await _client.GetAsync(
            $"/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&code_challenge={challenge}&code_challenge_method=S256&state=s&resource={Uri.EscapeDataString(resource)}");
    }

    [Theory]
    [InlineData(AuthBase + "/mcp")]
    [InlineData(PublicBase + "/mcp")]
    public async Task Authorize_accepts_the_resource_and_sends_HaloPSA_the_auth_base_callback(string resource) {
        using var consent = await AuthorizeAsync(resource);
        using var authorize = await BrowserSignIn.AnswerAsync(_client, consent);

        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var halo = authorize.Headers.Location!;
        Assert.StartsWith(HaloUrl, halo.ToString(), StringComparison.Ordinal);
        Assert.Equal(AuthBase + "/callback", QueryHelpers.ParseQuery(halo.Query)["redirect_uri"].ToString());
    }

    [Theory]
    [InlineData("https://other.example.com/mcp")]
    [InlineData(PublicBase + "/other")]
    [InlineData(AuthBase + "/other")]
    public async Task Authorize_still_rejects_foreign_resources(string resource) {
        using var authorize = await AuthorizeAsync(resource);

        Assert.Equal(HttpStatusCode.BadRequest, authorize.StatusCode);
        Assert.Contains("invalid_target", await authorize.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discovery_metadata_uses_the_auth_base_url() {
        var resource = await _client.GetFromJsonAsync<JsonElement>("/.well-known/oauth-protected-resource/mcp");
        Assert.Equal(AuthBase + "/mcp", resource.GetProperty("resource").GetString());
        Assert.Equal(AuthBase, resource.GetProperty("authorization_servers")[0].GetString());

        var server = await _client.GetFromJsonAsync<JsonElement>("/.well-known/oauth-authorization-server");
        Assert.Equal(AuthBase, server.GetProperty("issuer").GetString());
        Assert.Equal(AuthBase + "/authorize", server.GetProperty("authorization_endpoint").GetString());
    }

    [Fact]
    public void User_facing_links_and_the_webhook_target_use_the_public_url() {
        Assert.Equal(PublicBase + "/login", HaloPsaMcpConstants.GetLoginUrl(_config));
        Assert.Equal(PublicBase + "/webhooks/halopsa", CacheWebhookSetup.WebhookUrl(_config));
        Assert.Equal(AuthBase + "/callback", AppConfigRuntime.OAuthCallbackUrl(_config));
    }

    [Fact]
    public void Port_fallback_moves_the_auth_base_but_not_a_separate_public_url() {
        AppConfigRuntime.EffectivePublicBaseUrl = "http://localhost:45678";
        try {
            Assert.Equal("http://localhost:45678/callback", AppConfigRuntime.OAuthCallbackUrl(_config));
            Assert.Equal(PublicBase + "/login", HaloPsaMcpConstants.GetLoginUrl(_config));
        } finally {
            AppConfigRuntime.EffectivePublicBaseUrl = null;
        }
    }
}
