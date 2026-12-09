using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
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
    public async Task Previews_then_creates_the_webhook_when_it_is_missing() {
        var client = await ClientAsync();
        JsonNode? created = null;
        _halo = r => r.Method == HttpMethod.Post
            ? Created(out created, r)
            : r.RequestUri!.AbsolutePath == "/api/Webhook"
                ? Json(created is null ? "[]" : $$"""[{"id":"new-id","name":"HaloPSA MCP cache invalidation","url":"{{WebhookUrl}}"}]""")
                : Json(created!.ToJsonString());

        Assert.Equal("missing", (await CacheWebhookSetup.CheckAsync(client, _config, default)).State);

        var preview = Serialize(await CacheWebhookSetup.SetupAsync(client, _config, confirm: false, default));
        Assert.DoesNotContain(_requests, r => r.Method == HttpMethod.Post);
        Assert.DoesNotContain("s3cret", preview, StringComparison.Ordinal);
        Assert.Contains(WebhookUrl, preview, StringComparison.Ordinal);

        var applied = Serialize(await CacheWebhookSetup.SetupAsync(client, _config, confirm: true, default));
        var post = Assert.Single(_requests, r => r.Method == HttpMethod.Post);
        var body = JsonNode.Parse(post.Body!)![0]!;
        Assert.Equal("s3cret", (string?)body["basic_password"]);
        Assert.Equal("halopsa-mcp", (string?)body["basic_username"]);
        Assert.Equal(WebhookUrl, (string?)body["url"]);
        Assert.Equal([39, 76, 1032, 19], body["events"]!.AsArray().Select(e => (int)e!["eventno"]!).ToArray());
        Assert.Equal("ticket_id", (string?)body["mappings"]![0]!["key"]);
        Assert.Null(body["id"]);
        Assert.Contains("\"created\"", applied, StringComparison.Ordinal);
        Assert.Contains("\"active\"", applied, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repairs_an_existing_webhook_and_keeps_its_events() {
        var client = await ClientAsync();
        var existing = $$"""
            {"id":"hook-1","name":"HaloPSA MCP cache invalidation","url":"{{WebhookUrl}}","active":false,
             "authentication_type":1,"basic_username":"halopsa-mcp","payload_type":1,
             "mappings":[{"id":5,"fiusage":1,"finame":"ID","key":"ticket_id","send_value":true}],
             "events":[{"id":63,"eventno":76,"name":"Ticket Status Changed"}]}
            """;
        _halo = r => r.RequestUri!.AbsolutePath == "/api/Webhook" && r.Method == HttpMethod.Get
            ? Json($$"""[{"id":"hook-1","name":"HaloPSA MCP cache invalidation","url":"{{WebhookUrl}}"}]""")
            : Json(existing);

        var status = await CacheWebhookSetup.CheckAsync(client, _config, default);
        Assert.Equal("needs_update", status.State);
        Assert.Contains("webhook is disabled", status.Problems!);
        Assert.Contains("missing event: Closed", status.Problems!);

        await CacheWebhookSetup.SetupAsync(client, _config, confirm: true, default);
        var body = JsonNode.Parse(Assert.Single(_requests, r => r.Method == HttpMethod.Post).Body!)![0]!;
        Assert.Equal("hook-1", (string?)body["id"]);
        Assert.True((bool)body["active"]!);
        var events = body["events"]!.AsArray();
        Assert.Equal(63, (int)events[0]!["id"]!);
        Assert.Equal(4, events.Count);
        Assert.Single(body["mappings"]!.AsArray());
    }

    private async Task<HaloPsaClient> ClientAsync() {
        var context = await _fixture.SignInAsync("halo-access");
        return (await _fixture.Factory.CreateClientAsync(context))!;
    }

    private static HttpResponseMessage Created(out JsonNode? created, HttpRequestMessage request) {
        var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())![0]!.DeepClone();
        body["id"] = "new-id";
        created = body;
        return Json("{}");
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
