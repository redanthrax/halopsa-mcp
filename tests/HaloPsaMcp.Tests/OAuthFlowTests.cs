using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.Hosting;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class OAuthFlowTests : IAsyncLifetime {
    private const string RedirectUri = "https://client.example/callback";
    private const string HaloUrl = "https://tenant.halopsa.example";
    private const string WebhookSecret = "webhook-test-secret";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-oauth-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private readonly List<HttpRequestMessage> _haloRequests = [];
    private readonly ManualTimeProvider _clock = new();
    private int _haloTokenCalls;
    private int _haloExpiresIn = 3600;
    private Exception? _haloUnreachable;
    private WebApplication? _app;
    private HttpClient _client = null!;

    public async Task InitializeAsync() {
        Directory.CreateDirectory(_tempDir);
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", RedirectUri);
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("HALOPSA_TOKEN_STORE_BACKEND", null);
        SetEnv("HALOPSA_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("HALOPSA_WEBHOOK_SECRET", WebhookSecret);
        SetEnv("HALOPSA_WEBHOOK_USERNAME", null);
        SetEnv("HALOPSA_API_CATALOG", "off");

        var halo = new StubHttpHandler { Responder = RespondAsHaloPsa };
        var config = new AppConfig {
            AuthBaseUrl = "http://localhost",
            PublicBaseUrl = "http://localhost",
            HttpPort = 3000,
            HaloPsa = new HaloPsaSettings {
                Url = HaloUrl,
                ClientId = "halo-client",
                TokenStorePath = Path.Combine(_tempDir, "tokens.json")
            }
        };
        _app = HttpHost.Build([], config, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(halo)));
            builder.Services.AddSingleton<TimeProvider>(_clock);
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

    private HttpResponseMessage RespondAsHaloPsa(HttpRequestMessage request) {
        if (_haloUnreachable is { } failure) {
            throw failure;
        }
        _haloRequests.Add(request);
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/auth/token") {
            var n = Interlocked.Increment(ref _haloTokenCalls);
            return Json($$"""{"access_token":"halo_access_{{n}}","refresh_token":"halo_refresh_{{n}}","expires_in":{{_haloExpiresIn}}}""");
        }
        if (path == "/api/Status") {
            return Json("""[{"id":1,"name":"New"}]""");
        }
        if (path == "/api/Actions" && request.Method == HttpMethod.Post) {
            return Json("""[{"id":901,"ticket_id":5}]""");
        }
        if (path == "/api/Tickets" && request.Method == HttpMethod.Post) {
            return new HttpResponseMessage(HttpStatusCode.InternalServerError) {
                Content = new StringContent("secret upstream detail", Encoding.UTF8, "text/plain")
            };
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static readonly string BrowserId = new('a', 64);

    private string PendingSignIn(bool desktop) {
        var state = Guid.NewGuid().ToString("N");
        _app!.Services.GetRequiredService<IOAuthFlowStore>().AddPending(state, new PendingAuth {
            HaloPsaVerifier = "verifier",
            ClientRedirectUri = "http://localhost/success",
            ClientCodeChallenge = "challenge",
            ClientCode = desktop ? "" : "client-code",
            Expires = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds(),
            IsDirectLogin = desktop,
            Approved = true,
            BrowserHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(BrowserId)))
        });
        return state;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sign_in_says_when_HaloPSA_does_not_answer(bool timeout) {
        var state = PendingSignIn(desktop: false);
        _haloUnreachable = timeout
            ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException())
            : new HttpRequestException("Connection refused");

        using var response = await BrowserSignIn.GetAsync(
            _client, $"/callback?code=halo-code&state={state}", "halopsa-mcp-signin=" + BrowserId);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("didn't answer", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_direct_login_creates_the_desktop_session() {
        using var response = await _client.GetAsync($"/callback?code=halo-code&state={PendingSignIn(desktop: true)}");
        TokenStoreRuntime.DisableDefaultFallback = false;

        var session = await _app!.Services.GetRequiredService<ITokenStore>().GetDefaultTokenAsync();

        Assert.True(session?.Desktop);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (string Verifier, string Challenge) Pkce() {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<string> RegisterClientAsync() {
        using var response = await _client.PostAsJsonAsync("/register",
            new { redirect_uris = new[] { RedirectUri }, client_name = "oauth-flow-test" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
    }

    private Task<HttpResponseMessage> ConsentAsync(string clientId, string challenge) => _client.GetAsync(
        $"/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
        $"&code_challenge={challenge}&code_challenge_method=S256&state=client-state");

    [Fact]
    public async Task Consent_names_the_destination_and_escapes_the_client_name() {
        using var registered = await _client.PostAsJsonAsync("/register",
            new { redirect_uris = new[] { RedirectUri }, client_name = "<b>Evil</b>\u202e\nname" });
        var clientId = (await registered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;

        using var consent = await ConsentAsync(clientId, Pkce().Challenge);
        var html = await consent.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
        Assert.Contains("<code>client.example</code>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;Evil&lt;/b&gt;name", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>Evil", html, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", consent.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        var cookie = Assert.Single(consent.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cancelling_returns_access_denied_to_the_client() {
        using var consent = await ConsentAsync(await RegisterClientAsync(), Pkce().Challenge);
        using var cancelled = await BrowserSignIn.AnswerAsync(_client, consent, "cancel");

        Assert.Equal(RedirectUri + "?error=access_denied&state=client-state", cancelled.Headers.Location!.ToString());
        Assert.Equal(0, _haloTokenCalls);
    }

    [Fact]
    public async Task A_sign_in_can_only_be_approved_and_finished_in_the_browser_that_started_it() {
        var clientId = await RegisterClientAsync();
        var otherBrowser = "halopsa-mcp-signin=" + new string('a', 64);

        using var first = await ConsentAsync(clientId, Pkce().Challenge);
        using var approvedElsewhere = await BrowserSignIn.AnswerAsync(_client, first, cookie: otherBrowser);
        Assert.Equal(HttpStatusCode.BadRequest, approvedElsewhere.StatusCode);

        using var second = await ConsentAsync(clientId, Pkce().Challenge);
        using var approved = await BrowserSignIn.AnswerAsync(_client, second);
        var state = QueryHelpers.ParseQuery(approved.Headers.Location!.Query)["state"].ToString();
        using var finishedElsewhere = await BrowserSignIn.GetAsync(_client, $"/callback?code=halo-code&state={state}", otherBrowser);
        Assert.Equal(HttpStatusCode.BadRequest, finishedElsewhere.StatusCode);
        Assert.Equal(0, _haloTokenCalls);
    }

    [Fact]
    public async Task The_callback_refuses_a_request_nobody_approved() {
        using var consent = await ConsentAsync(await RegisterClientAsync(), Pkce().Challenge);
        var request = await BrowserSignIn.RequestIdAsync(consent);

        using var callback = await BrowserSignIn.GetAsync(
            _client, $"/callback?code=halo-code&state={request}", BrowserSignIn.Cookie(consent));

        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        Assert.Equal(0, _haloTokenCalls);
    }

    private async Task<string> AuthorizeAndCallbackAsync(string clientId, string challenge) {
        using var consent = await ConsentAsync(clientId, challenge);
        using var authorize = await BrowserSignIn.AnswerAsync(_client, consent);
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var haloAuthorize = authorize.Headers.Location!;
        Assert.StartsWith(HaloUrl, haloAuthorize.ToString(), StringComparison.Ordinal);
        var haloState = QueryHelpers.ParseQuery(haloAuthorize.Query)["state"].ToString();

        using var callback = await BrowserSignIn.GetAsync(
            _client, $"/callback?code=halo-code&state={haloState}", BrowserSignIn.Cookie(consent));
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var back = callback.Headers.Location!;
        Assert.StartsWith(RedirectUri, back.ToString(), StringComparison.Ordinal);
        var query = QueryHelpers.ParseQuery(back.Query);
        Assert.Equal("client-state", query["state"].ToString());
        return query["code"].ToString();
    }

    private Task<HttpResponseMessage> ExchangeCodeAsync(string clientId, string code, string verifier) =>
        _client.PostAsync("/token", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["client_id"] = clientId,
            ["redirect_uri"] = RedirectUri
        }));

    private Task<HttpResponseMessage> CallToolAsync(string? bearer, string tool, object? arguments = null) =>
        McpRequestAsync(bearer, "tools/call", tool, arguments ?? new { });

    private async Task<HttpResponseMessage> McpRequestAsync(string? bearer, string method, string? tool, object arguments) {
        var parameters = new Dictionary<string, object> {
            ["_meta"] = new Dictionary<string, object> {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new { },
                ["io.modelcontextprotocol/clientInfo"] = new { name = "t", version = "0" }
            }
        };
        if (tool is not null) {
            parameters["name"] = tool;
            parameters["arguments"] = arguments;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent(JsonSerializer.Serialize(new {
                jsonrpc = "2.0",
                id = 1,
                method,
                @params = parameters
            }), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", method);
        if (tool is not null) {
            request.Headers.Add("Mcp-Name", tool);
        }
        if (bearer is not null) {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        return await _client.SendAsync(request);
    }

    private static async Task<JsonElement> ToolResultAsync(HttpResponseMessage response) {
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim())
            .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..] ?? body;
        return JsonElement.Parse(data).GetProperty("result");
    }

    private static async Task<string> ToolTextAsync(HttpResponseMessage response) =>
        (await ToolResultAsync(response)).GetProperty("content")[0].GetProperty("text").GetString()!;

    private async Task<string> SignInAsync() =>
        (await SignInForTokensAsync()).GetProperty("access_token").GetString()!;

    private string _signedInClientId = "";

    private async Task<JsonElement> SignInForTokensAsync() {
        var clientId = await RegisterClientAsync();
        _signedInClientId = clientId;
        var (verifier, challenge) = Pkce();
        var code = await AuthorizeAndCallbackAsync(clientId, challenge);
        using var tokenResponse = await ExchangeCodeAsync(clientId, code, verifier);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        return await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
    }

    private Task<HttpResponseMessage> RefreshAsync(string refreshToken, string? clientId) {
        var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken };
        if (clientId is not null) {
            form["client_id"] = clientId;
        }
        return _client.PostAsync("/token", new FormUrlEncodedContent(form));
    }

    private static async Task AssertInvalidGrantAsync(HttpResponseMessage response) {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_grant", body.GetProperty("error").GetString());
    }

    private static void AssertInvalidToken(HttpResponseMessage response) {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("error=\"invalid_token\"", response.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Authorize_rejects_a_client_registered_before_its_redirect_left_the_allowlist() {
        var clientId = await RegisterClientAsync();
        Environment.SetEnvironmentVariable("MCP_DCR_ALLOWED_REDIRECT_URIS", "https://claude.ai/api/mcp/auth_callback");

        using var authorize = await _client.GetAsync(
            $"/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&code_challenge={Pkce().Challenge}&code_challenge_method=S256&state=s");

        Assert.Equal(HttpStatusCode.BadRequest, authorize.StatusCode);
        Assert.Contains("MCP_DCR_ALLOWED_REDIRECT_URIS", await authorize.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discovery_advertises_the_authorization_server() {
        var metadata = await _client.GetFromJsonAsync<JsonElement>("/.well-known/oauth-authorization-server");

        Assert.EndsWith("/authorize", metadata.GetProperty("authorization_endpoint").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("/token", metadata.GetProperty("token_endpoint").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("/register", metadata.GetProperty("registration_endpoint").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Full_flow_issues_a_bearer_that_reaches_HaloPsa_and_can_be_refreshed() {
        var clientId = await RegisterClientAsync();
        var (verifier, challenge) = Pkce();
        var code = await AuthorizeAndCallbackAsync(clientId, challenge);

        using var tokenResponse = await ExchangeCodeAsync(clientId, code, verifier);
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var tokens = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        var accessToken = tokens.GetProperty("access_token").GetString()!;
        var refreshToken = tokens.GetProperty("refresh_token").GetString()!;

        using var unauthenticated = await CallToolAsync(null, "halopsa_list_lookups", new { kind = "status" });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        using var toolResponse = await CallToolAsync(accessToken, "halopsa_list_lookups", new { kind = "status" });
        Assert.Equal(HttpStatusCode.OK, toolResponse.StatusCode);
        Assert.Contains("\"New\"", await ToolTextAsync(toolResponse), StringComparison.Ordinal);
        var statusCall = Assert.Single(_haloRequests, r => r.RequestUri!.AbsolutePath == "/api/Status");
        Assert.Equal("halo_access_1", statusCall.Headers.Authorization!.Parameter);

        using var refreshed = await RefreshAsync(refreshToken, clientId);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = await refreshed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(refreshToken, rotated.GetProperty("refresh_token").GetString());

        using var reuse = await RefreshAsync(refreshToken, clientId);
        Assert.Equal(HttpStatusCode.BadRequest, reuse.StatusCode);
    }

    [Fact]
    public async Task Code_exchange_rejects_a_wrong_verifier_and_a_reused_code() {
        var clientId = await RegisterClientAsync();
        var (_, challenge) = Pkce();
        var code = await AuthorizeAndCallbackAsync(clientId, challenge);

        using var wrongVerifier = await ExchangeCodeAsync(clientId, code, Pkce().Verifier);
        Assert.Equal(HttpStatusCode.BadRequest, wrongVerifier.StatusCode);

        var (verifier2, challenge2) = Pkce();
        var code2 = await AuthorizeAndCallbackAsync(clientId, challenge2);
        using var first = await ExchangeCodeAsync(clientId, code2, verifier2);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var reused = await ExchangeCodeAsync(clientId, code2, verifier2);
        Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
    }

    [Fact]
    public async Task Authorize_rejects_an_unregistered_redirect_uri() {
        var clientId = await RegisterClientAsync();

        using var response = await _client.GetAsync(
            $"/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString("https://attacker.example/cb")}" +
            $"&code_challenge={Pkce().Challenge}&code_challenge_method=S256");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task HaloPsa_failures_reach_the_client_as_a_tool_error_without_the_upstream_body() {
        var bearer = await SignInAsync();

        using var response = await CallToolAsync(bearer, "halopsa_create_ticket", new { summary = "x" });

        var result = await ToolResultAsync(response);
        Assert.True(result.GetProperty("isError").GetBoolean());
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Equal("HaloPSA error: POST /api/Tickets failed (500).", text);
        Assert.DoesNotContain("secret upstream detail", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Expired_access_token_is_rejected_without_refreshing_HaloPsa() {
        _haloExpiresIn = 60;
        var bearer = await SignInAsync();
        Assert.Equal(1, _haloTokenCalls);

        _clock.Advance(TimeSpan.FromMinutes(61));
        using var response = await CallToolAsync(bearer, "halopsa_list_lookups", new { kind = "status" });

        AssertInvalidToken(response);
        Assert.Equal(1, _haloTokenCalls);
    }

    [Fact]
    public async Task Refresh_issues_a_new_access_token_and_replaying_the_old_refresh_token_revokes_the_session() {
        _haloExpiresIn = 7200;
        var tokens = await SignInForTokensAsync();
        Assert.Equal(3600, tokens.GetProperty("expires_in").GetInt32());
        var oldAccess = tokens.GetProperty("access_token").GetString()!;
        var oldRefresh = tokens.GetProperty("refresh_token").GetString()!;

        using var refreshed = await RefreshAsync(oldRefresh, _signedInClientId);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = await refreshed.Content.ReadFromJsonAsync<JsonElement>();
        var newAccess = rotated.GetProperty("access_token").GetString()!;
        Assert.NotEqual(oldAccess, newAccess);
        Assert.NotEqual(oldRefresh, rotated.GetProperty("refresh_token").GetString());
        Assert.Equal(3600, rotated.GetProperty("expires_in").GetInt32());

        using (var old = await CallToolAsync(oldAccess, "halopsa_list_lookups", new { kind = "status" })) {
            AssertInvalidToken(old);
        }
        using (var current = await CallToolAsync(newAccess, "halopsa_list_lookups", new { kind = "status" })) {
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        }

        using var replay = await RefreshAsync(oldRefresh, _signedInClientId);
        await AssertInvalidGrantAsync(replay);
        using var afterRevoke = await CallToolAsync(newAccess, "halopsa_list_lookups", new { kind = "status" });
        AssertInvalidToken(afterRevoke);
    }

    [Fact]
    public async Task Refresh_is_refused_once_the_session_is_older_than_the_maximum_age() {
        var tokens = await SignInForTokensAsync();
        var refreshToken = tokens.GetProperty("refresh_token").GetString()!;

        _clock.Advance(TimeSpan.FromDays(31));
        using var response = await RefreshAsync(refreshToken, _signedInClientId);

        await AssertInvalidGrantAsync(response);
        using var again = await RefreshAsync(refreshToken, _signedInClientId);
        await AssertInvalidGrantAsync(again);
    }

    [Theory]
    [InlineData("other-client")]
    [InlineData(null)]
    public async Task A_refresh_token_presented_by_another_client_or_none_revokes_the_session(string? presentedBy) {
        var tokens = await SignInForTokensAsync();
        var bearer = tokens.GetProperty("access_token").GetString()!;

        using var stolen = await RefreshAsync(tokens.GetProperty("refresh_token").GetString()!, presentedBy);

        await AssertInvalidGrantAsync(stolen);
        Assert.Null(await _app!.Services.GetRequiredService<ITokenStore>().GetTokenAsync(bearer));
        using var owner = await RefreshAsync(tokens.GetProperty("refresh_token").GetString()!, _signedInClientId);
        await AssertInvalidGrantAsync(owner);
    }

    [Fact]
    public async Task A_session_issued_without_a_client_keeps_refreshing_without_client_id() {
        var issued = await _app!.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
            "halo_access_unbound", "halo_refresh_unbound", _clock.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds());

        using var refreshed = await RefreshAsync(issued.RefreshToken, null);

        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/success")]
    public async Task Desktop_pages_are_not_served_in_http_mode(string path) {
        using var response = await _client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Login_in_http_mode_says_to_reconnect_and_starts_no_flow() {
        using var response = await _client.GetAsync("/login");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("reconnect the HaloPSA connector", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(_haloRequests);
    }

    [Fact]
    public async Task Sign_in_page_cannot_be_framed_or_cached() {
        using var response = await _client.GetAsync("/login");

        AssertSecurityHeaders(response);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Contains("no-cache", response.Headers.Pragma.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/callback")]
    public async Task Pages_load_only_their_own_stylesheet_fonts_and_icon(string path) {
        using var page = await _client.GetAsync(path);
        var html = await page.Content.ReadAsStringAsync();
        using var stylesheet = await _client.GetAsync("/assets/pages.css");
        var css = await stylesheet.Content.ReadAsStringAsync();

        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        Assert.DoesNotContain("<style", html, StringComparison.Ordinal);
        Assert.DoesNotContain("style=", html, StringComparison.Ordinal);
        Assert.DoesNotContain("://", css, StringComparison.Ordinal);
        Assert.Equal("text/css", stylesheet.Content.Headers.ContentType!.MediaType);

        var linked = Regex.Matches(html, "href=\"(assets/[^\"]+)\"").Select(m => "/" + m.Groups[1].Value);
        var fonts = Regex.Matches(css, "url\\(\"([^\"]+)\"\\)").Select(m => "/assets/" + m.Groups[1].Value).ToList();
        foreach (var asset in linked.Concat(fonts)) {
            using var response = await _client.GetAsync(asset);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Equal(3, fonts.Count);
    }

    [Fact]
    public async Task Unknown_page_assets_are_not_found() {
        using var response = await _client.GetAsync("/assets/FiraCode-LICENSE.txt");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Token_response_is_not_cached() {
        var clientId = await RegisterClientAsync();
        var (verifier, challenge) = Pkce();
        var code = await AuthorizeAndCallbackAsync(clientId, challenge);
        using var response = await ExchangeCodeAsync(clientId, code, verifier);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertSecurityHeaders(response);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task Health_response_gets_the_security_headers_but_stays_cacheable() {
        using var response = await _client.GetAsync("/health");

        AssertSecurityHeaders(response);
        Assert.Null(response.Headers.CacheControl);
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response) {
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    [Fact]
    public async Task Rejected_tool_input_reaches_the_client_with_the_reason() {
        var bearer = await SignInAsync();

        using var response = await CallToolAsync(bearer, "halopsa_api_invoke",
            new { endpoint = "/api/Report", method = "POST", body = """[{"sql":"SELECT 1"}]""" });

        var result = await ToolResultAsync(response);
        Assert.True(result.GetProperty("isError").GetBoolean());
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.StartsWith("Invalid request: POST to /api/Report is not allowed", text, StringComparison.Ordinal);
        Assert.DoesNotContain(_haloRequests, r => r.RequestUri!.AbsolutePath.Contains("/api/Report", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Api_invoke_runs_a_side_effect_write_only_after_a_confirmed_repeat_from_the_same_session() {
        var now = _clock.GetUtcNow();
        _app!.Services.GetRequiredService<ApiCatalogService>().SetLoaded(ApiCatalogFixture.Catalog(), "file", null, now, now);
        var bearer = await SignInAsync();
        var other = await SignInAsync();
        var body = new { ticket_id = 5, note = "Back online", sendemail = true };
        int ActionPosts() => _haloRequests.Count(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/Actions");

        using var first = await CallToolAsync(bearer, "halopsa_api_invoke", new { endpoint = "/api/Actions", method = "POST", body });
        var dryRun = JsonElement.Parse(await ToolTextAsync(first));
        Assert.True(dryRun.GetProperty("dry_run").GetBoolean());
        Assert.Equal("side-effect", dryRun.GetProperty("tier").GetString());
        Assert.Equal(0, ActionPosts());
        var token = dryRun.GetProperty("confirmation_token").GetString();

        var confirmed = new { endpoint = "/api/Actions", method = "POST", body, confirm = true, confirmation_token = token };
        using var hijack = await CallToolAsync(other, "halopsa_api_invoke", confirmed);
        var hijackResult = await ToolResultAsync(hijack);
        Assert.True(hijackResult.GetProperty("isError").GetBoolean());
        Assert.Contains("different request or session", hijackResult.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);

        using var second = await CallToolAsync(bearer, "halopsa_api_invoke", confirmed);
        var executed = JsonElement.Parse(await ToolTextAsync(second));
        Assert.True(executed.GetProperty("executed").GetBoolean());
        Assert.Equal("901", executed.GetProperty("record_id").GetString());
        Assert.Equal(1, ActionPosts());

        using var replay = await CallToolAsync(bearer, "halopsa_api_invoke", confirmed);
        var replayText = await ToolTextAsync(replay);
        Assert.StartsWith("Invalid request: the confirmation token has already been used", replayText, StringComparison.Ordinal);
        Assert.Equal(1, ActionPosts());
    }

    [Fact]
    public async Task Tool_list_offers_the_catalog_tools_with_annotations_and_not_api_call() {
        var bearer = await SignInAsync();

        using var response = await McpRequestAsync(bearer, "tools/list", null, new { });
        var tools = (await ToolResultAsync(response)).GetProperty("tools").EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!);

        Assert.False(tools.ContainsKey("halopsa_api_call"));
        Assert.True(tools["halopsa_api_get"].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.True(tools["halopsa_api_invoke"].GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
        Assert.True(tools.ContainsKey("halopsa_api_search") && tools.ContainsKey("halopsa_api_describe"));
    }

    [Fact]
    public async Task A_stateful_mcp_session_rejects_requests_from_another_user() {
        var owner = await SignInAsync();
        var other = await SignInAsync();

        using var init = await StatefulMcpAsync(owner, null, new {
            jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "t", version = "0" } }
        });
        Assert.Equal(HttpStatusCode.OK, init.StatusCode);
        var sessionId = init.Headers.GetValues("Mcp-Session-Id").Single();

        var list = new { jsonrpc = "2.0", id = 2, method = "tools/list" };
        using var hijack = await StatefulMcpAsync(other, sessionId, list);
        using var mine = await StatefulMcpAsync(owner, sessionId, list);

        Assert.Equal(HttpStatusCode.Forbidden, hijack.StatusCode);
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
    }

    [Fact]
    public async Task Registration_refuses_too_many_or_too_long_redirect_uris() {
        using var many = await _client.PostAsJsonAsync("/register",
            new { redirect_uris = Enumerable.Repeat(RedirectUri, 11) });
        using var longUri = await _client.PostAsJsonAsync("/register",
            new { redirect_uris = new[] { RedirectUri + "/" + new string('a', 2_048) } });

        Assert.Equal(HttpStatusCode.BadRequest, many.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, longUri.StatusCode);
    }

    [Fact]
    public async Task Registering_more_clients_does_not_raise_the_sign_in_limit_past_the_address_ceiling() {
        var clients = _app!.Services.GetRequiredService<ClientRegistrationStore>();
        var accepted = 0;
        for (var c = 0; c < 15; c++) {
            await clients.AddAsync(new RegisteredClient {
                ClientId = "client" + c, RedirectUris = [RedirectUri], CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            for (var i = 0; i < 50; i++) {
                using var response = await _client.GetAsync($"/authorize?client_id=client{c}");
                accepted += response.StatusCode == HttpStatusCode.TooManyRequests ? 0 : 1;
            }
        }

        Assert.Equal(HostingSetup.OAuthPermitsPerIp, accepted);
    }

    private async Task<HttpResponseMessage> StatefulMcpAsync(string bearer, string? sessionId, object message) {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (sessionId is not null) {
            request.Headers.Add("Mcp-Session-Id", sessionId);
            request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        }
        return await _client.SendAsync(request);
    }

    [Fact]
    public async Task HaloPsa_webhook_requires_its_credentials() {
        using var anonymous = await _client.PostAsync("/webhooks/halopsa",
            new StringContent("""{"ticket_id":42}""", Encoding.UTF8, "application/json"));
        using var wrong = await PostWebhookAsync("""{"ticket_id":42}""", "wrong");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
    }

    [Fact]
    public async Task HaloPsa_webhook_evicts_cached_reads_of_the_changed_ticket_only() {
        var cache = _app!.Services.GetRequiredService<HaloPsaReadCache>();
        var tenant = HaloPsaReadCache.TenantKey(_app.Services.GetRequiredService<HaloPsaConfig>());
        var fetches = 0;
        Task<int> ReadTicket42() => cache.GetOrFetchAsync(tenant, "session-1", HaloPsaCacheTier.Reference,
            "GET /api/Tickets/42", "", [HaloPsaCacheTags.Ticket(42)], _ => Task.FromResult(++fetches), CancellationToken.None);

        await ReadTicket42();
        await ReadTicket42();
        Assert.Equal(1, fetches);

        using var otherTicket = await PostWebhookAsync("""{"ticket_id":7}""", WebhookSecret);
        using var noTicket = await PostWebhookAsync("""{"client_id":70}""", WebhookSecret);
        await ReadTicket42();
        Assert.Equal(HttpStatusCode.NoContent, otherTicket.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, noTicket.StatusCode);
        Assert.Equal(1, fetches);

        using var thisTicket = await PostWebhookAsync("""[{"ticket_id":"42","client_id":70}]""", WebhookSecret);
        await ReadTicket42();
        Assert.Equal(HttpStatusCode.NoContent, thisTicket.StatusCode);
        Assert.Equal(2, fetches);
    }

    private Task<HttpResponseMessage> PostWebhookAsync(string json, string password) {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/halopsa") {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("halopsa-mcp:" + password)));
        return _client.SendAsync(request);
    }
}
