using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class CacheWebhookSetupTests : IAsyncLifetime {
    private const string PublicUrl = "https://mcp.example.com";
    private const string WebhookUrl = PublicUrl + "/webhooks/halopsa";
    private readonly List<(HttpMethod Method, string Path, string? Body)> _requests = [];
    private readonly AppConfig _config = new() { AuthBaseUrl = PublicUrl, PublicBaseUrl = PublicUrl };
    private HaloPsaTestHelpers.Fixture _fixture = null!;
    private Func<HttpRequestMessage, HttpResponseMessage> _halo = _ => Json("[]");
    private readonly ApiConfirmationTokens _tokens = new(
        DataProtectionProvider.Create("HaloPsaMcp.Tests.Webhook"), new MemoryApiConfirmationReplayStore(TimeProvider.System), TimeProvider.System);
    private McpHostMode _priorMode;

    public async Task InitializeAsync() {
        _priorMode = McpRuntime.HostMode;
        McpRuntime.HostMode = McpHostMode.Http;
        AppConfigRuntime.EffectivePublicBaseUrl = null;
        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, "s3cret");
        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.UsernameEnv, null);
        var handler = new StubHttpHandler {
            Responder = r => {
                _requests.Add((r.Method, r.RequestUri!.AbsolutePath, r.Content?.ReadAsStringAsync().GetAwaiter().GetResult()));
                return _halo(r);
            }
        };
        _fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);
    }

    public async Task DisposeAsync() {
        McpRuntime.HostMode = _priorMode;
        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, null);
        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task Reports_why_it_cannot_set_up_the_webhook() {
        var client = await ClientAsync();

        McpRuntime.HostMode = McpHostMode.DesktopStdio;
        Assert.Equal("unavailable", (await CacheWebhookSetup.CheckAsync(client, _config, default)).State);
        McpRuntime.HostMode = McpHostMode.Http;

        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, null);
        var noSecret = await CacheWebhookSetup.CheckAsync(client, _config, default);
        Assert.Contains(HaloPsaWebhookEndpoint.WebhookSecretEnv, noSecret.Message, StringComparison.Ordinal);
        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, "s3cret");

        var local = new AppConfig { AuthBaseUrl = "http://localhost:3000", PublicBaseUrl = "http://localhost:3000" };
        Assert.Equal("unavailable", (await CacheWebhookSetup.CheckAsync(client, local, default)).State);
        Assert.Empty(_requests);

        _halo = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var refused = await CacheWebhookSetup.CheckAsync(client, _config, default);
        Assert.Equal("unavailable", refused.State);
        Assert.Contains("admin:webhooks", refused.NextStep, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Previews_then_creates_the_webhook_and_its_events_when_missing() {
        var client = await ClientAsync();
        var halo = new FakeHaloWebhooks();
        _halo = halo.Respond;

        Assert.Equal("missing", (await CacheWebhookSetup.CheckAsync(client, _config, default)).State);

        var preview = Serialize(await CacheWebhookSetup.SetupAsync(client, _config, confirm: false, default));
        Assert.DoesNotContain(_requests, r => r.Method == HttpMethod.Post);
        Assert.DoesNotContain("s3cret", preview, StringComparison.Ordinal);
        Assert.Contains(WebhookUrl, preview, StringComparison.Ordinal);

        var applied = Serialize(await CacheWebhookSetup.SetupAsync(client, _config, confirm: true, default));
        var webhookPost = JsonNode.Parse(Assert.Single(_requests, r => r.Path == "/api/Webhook" && r.Method == HttpMethod.Post).Body!)![0]!;
        Assert.Equal("s3cret", (string?)webhookPost["basic_password"]);
        Assert.Equal("halopsa-mcp", (string?)webhookPost["basic_username"]);
        Assert.Equal(WebhookUrl, (string?)webhookPost["url"]);
        Assert.Equal("ticket_id", (string?)webhookPost["mappings"]![0]!["key"]);
        Assert.Null(webhookPost["id"]);
        var events = JsonNode.Parse(Assert.Single(_requests, r => r.Path == "/api/Notification").Body!)!.AsArray();
        Assert.Equal([3, 19, 39, 76, 1032, 1072, 1010, 1011, 1012, 1013, 1014, 1015, 1016, 1017, 1018, 1024, 1025, 1026, 1198, 1199, 1200],
            events.Select(e => (int)e!["eventno"]!).ToArray());
        Assert.Contains(events, e => (string?)e!["name"] == "Client Updated");
        Assert.All(events, e => Assert.Equal(FakeHaloWebhooks.NewId, (string?)e!["webhook_id"]));
        Assert.Contains("\"created\"", applied, StringComparison.Ordinal);
        Assert.Contains("\"active\"", applied, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_setup_tool_asks_the_user_before_applying_whatever_confirm_says() {
        _fixture.ContextAccessor.HttpContext = await _fixture.SignInAsync("halo-access");
        _halo = new FakeHaloWebhooks().Respond;
        var policy = new ApiPolicy(new ApiPolicyOptions());

        await using (var decliner = await ElicitingMcpClient.StartAsync(false)) {
            var declined = await decliner.RunAsync((server, ct) => HaloPsaMcpTools.HalopsaSetupCacheWebhook(
                _fixture.Factory, _fixture.ContextAccessor, _config, policy, _tokens, confirm: true, server: server, cancellationToken: ct));

            Assert.Single(decliner.Prompts);
            Assert.Contains("The user declined", declined, StringComparison.Ordinal);
            Assert.DoesNotContain("confirmation_token", declined, StringComparison.Ordinal);
            Assert.DoesNotContain(_requests, r => r.Method == HttpMethod.Post);
        }

        await using var approver = await ElicitingMcpClient.StartAsync(true);
        var applied = await approver.RunAsync((server, ct) => HaloPsaMcpTools.HalopsaSetupCacheWebhook(
            _fixture.Factory, _fixture.ContextAccessor, _config, policy, _tokens, server: server, cancellationToken: ct));

        Assert.Contains("\"created\"", applied, StringComparison.Ordinal);
        Assert.Single(_requests, r => r.Path == "/api/Webhook" && r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Required_human_confirmation_refuses_the_setup_tool_without_elicitation_and_returns_no_token() {
        _fixture.ContextAccessor.HttpContext = await _fixture.SignInAsync("halo-access");
        _halo = new FakeHaloWebhooks().Respond;
        var policy = new ApiPolicy(new ApiPolicyOptions { RequireHumanConfirmation = true });

        var preview = await HaloPsaMcpTools.HalopsaSetupCacheWebhook(_fixture.Factory, _fixture.ContextAccessor, _config, policy, _tokens);
        var refused = await HaloPsaMcpTools.HalopsaSetupCacheWebhook(_fixture.Factory, _fixture.ContextAccessor, _config, policy, _tokens, confirm: true);

        Assert.DoesNotContain("confirmation_token", preview, StringComparison.Ordinal);
        Assert.DoesNotContain("confirmation_token", refused, StringComparison.Ordinal);
        Assert.Contains("requires a person to confirm", refused, StringComparison.Ordinal);
        Assert.DoesNotContain(_requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Without_elicitation_the_setup_tool_applies_only_with_its_single_use_token() {
        _fixture.ContextAccessor.HttpContext = await _fixture.SignInAsync("halo-access");
        _halo = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/api/Webhook" ? Json("""{"id":"new-id"}""") : Json("[]");
        var policy = new ApiPolicy(new ApiPolicyOptions());
        Task<string> CallAsync(bool confirm = false, string? token = null) =>
            HaloPsaMcpTools.HalopsaSetupCacheWebhook(_fixture.Factory, _fixture.ContextAccessor, _config, policy, _tokens, confirm, token);
        int Posts() => _requests.Count(r => r.Path == "/api/Webhook" && r.Method == HttpMethod.Post);

        var preview = JsonNode.Parse(await CallAsync())!;
        var token = (string)preview["confirmation_token"]!;
        var confirmAlone = JsonNode.Parse(await CallAsync(confirm: true))!;
        var forged = await Assert.ThrowsAsync<ToolInputException>(() => CallAsync(confirm: true, token: "not-a-token"));
        Assert.Equal(0, Posts());

        var applied = await CallAsync(confirm: true, token: token);
        var replay = await Assert.ThrowsAsync<ToolInputException>(() => CallAsync(confirm: true, token: token));

        Assert.NotNull(preview["expires_at"]);
        Assert.NotNull(confirmAlone["confirmation_token"]);
        Assert.Contains("invalid", forged.Message, StringComparison.Ordinal);
        Assert.Contains("\"created\"", applied, StringComparison.Ordinal);
        Assert.Contains("already been used", replay.Message, StringComparison.Ordinal);
        Assert.Equal(1, Posts());
    }

    [Fact]
    public async Task A_setup_tool_token_is_bound_to_the_session() {
        _halo = new FakeHaloWebhooks().Respond;
        var policy = new ApiPolicy(new ApiPolicyOptions());
        _fixture.ContextAccessor.HttpContext = await _fixture.SignInAsync("halo-access");
        var token = (string)JsonNode.Parse(await HaloPsaMcpTools.HalopsaSetupCacheWebhook(
            _fixture.Factory, _fixture.ContextAccessor, _config, policy, _tokens))!["confirmation_token"]!;

        _fixture.ContextAccessor.HttpContext = await _fixture.SignInAsync("halo-access-other");
        var other = await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaSetupCacheWebhook(
            _fixture.Factory, _fixture.ContextAccessor, _config, policy, _tokens, confirm: true, confirmation_token: token));

        Assert.Contains("different request or session", other.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Preview_targets_the_public_url_when_it_differs_from_the_auth_base_url() {
        var client = await ClientAsync();
        _halo = new FakeHaloWebhooks().Respond;
        var split = new AppConfig { AuthBaseUrl = "http://localhost:3000", PublicBaseUrl = PublicUrl };

        var preview = Serialize(await CacheWebhookSetup.SetupAsync(client, split, confirm: false, default));

        Assert.Contains(WebhookUrl, preview, StringComparison.Ordinal);
        Assert.DoesNotContain("localhost", preview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repairs_an_existing_webhook_and_adds_only_missing_events() {
        var client = await ClientAsync();
        var halo = new FakeHaloWebhooks();
        halo.Seed("hook-1", WebhookUrl, active: false, events: [76, 1011]);
        _halo = halo.Respond;

        var status = await CacheWebhookSetup.CheckAsync(client, _config, default);
        Assert.Equal("needs_update", status.State);
        Assert.Contains("webhook is disabled", status.Problems!);
        Assert.Contains("missing event: Closed", status.Problems!);
        Assert.Contains("missing event: Asset Updated", status.Problems!);
        Assert.DoesNotContain("missing event: Client Updated", status.Problems!);

        await CacheWebhookSetup.SetupAsync(client, _config, confirm: true, default);
        var body = JsonNode.Parse(Assert.Single(_requests, r => r.Path == "/api/Webhook" && r.Method == HttpMethod.Post).Body!)![0]!;
        Assert.Equal("hook-1", (string?)body["id"]);
        Assert.True((bool)body["active"]!);
        Assert.Single(body["mappings"]!.AsArray());
        var added = JsonNode.Parse(Assert.Single(_requests, r => r.Path == "/api/Notification").Body!)!.AsArray();
        Assert.Equal(CacheWebhookSetup.Events.Select(e => e.Number).Where(n => n is not (76 or 1011)).ToArray(),
            added.Select(e => (int)e!["eventno"]!).ToArray());
        Assert.Equal("active", (await CacheWebhookSetup.CheckAsync(client, _config, default)).State);
    }

    // Behaves like HaloPSA: events inside a webhook body are ignored; they're notifications linked by webhook_id.
    private sealed class FakeHaloWebhooks {
        internal const string NewId = "new-id";
        private readonly Dictionary<string, JsonObject> _webhooks = [];

        internal void Seed(string id, string url, bool active, int[] events) =>
            _webhooks[id] = new JsonObject {
                ["id"] = id, ["name"] = CacheWebhookSetup.WebhookName, ["url"] = url, ["active"] = active,
                ["authentication_type"] = 1, ["basic_username"] = "halopsa-mcp", ["payload_type"] = 1,
                ["mappings"] = new JsonArray(new JsonObject { ["id"] = 5, ["fiusage"] = 1, ["finame"] = "ID", ["key"] = "ticket_id" }),
                ["events"] = new JsonArray([.. events.Select(n => (JsonNode)new JsonObject { ["eventno"] = n })])
            };

        internal HttpResponseMessage Respond(HttpRequestMessage request) {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post) {
                var items = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsArray();
                if (path == "/api/Notification") {
                    foreach (var e in items) {
                        ((JsonArray)_webhooks[(string)e!["webhook_id"]!]["events"]!).Add(new JsonObject { ["eventno"] = (int)e["eventno"]! });
                    }
                    return Json("{}");
                }
                var hook = (JsonObject)items[0]!.DeepClone();
                var id = (string?)hook["id"] ?? NewId;
                var events = _webhooks.TryGetValue(id, out var prior) ? prior["events"]!.DeepClone() : new JsonArray();
                hook["id"] = id;
                hook.Remove("basic_password");
                hook["events"] = events;
                _webhooks[id] = hook;
                return Json(hook.ToJsonString());
            }
            if (path == "/api/Webhook") {
                return Json(new JsonArray([.. _webhooks.Values.Select(w => (JsonNode)new JsonObject {
                    ["id"] = w["id"]!.DeepClone(), ["name"] = w["name"]!.DeepClone(), ["url"] = w["url"]!.DeepClone()
                })]).ToJsonString());
            }
            return Json(_webhooks[path["/api/Webhook/".Length..]].ToJsonString());
        }
    }

    private async Task<HaloPsaClient> ClientAsync() {
        var context = await _fixture.SignInAsync("halo-access");
        return (await _fixture.Factory.CreateClientAsync(context))!;
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
