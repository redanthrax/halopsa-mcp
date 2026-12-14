using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Hosting;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Workflow;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class McpResourcesAndCompletionsTests : IAsyncLifetime {
    private const string HaloUrl = "https://tenant.halopsa.example";
    private const string WebhookSecret = "webhook-res-secret";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-resources-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private readonly RecordingNotifier _notifier = new();
    private WebApplication? _app;
    private HttpClient _client = null!;

    private sealed class RecordingNotifier : IMcpResourceNotifier {
        public ConcurrentQueue<string> Notified { get; } = new();

        public Task NotifyUpdatedAsync(IEnumerable<string> uris, CancellationToken cancellationToken) {
            foreach (var uri in uris) {
                Notified.Enqueue(uri);
            }
            return Task.CompletedTask;
        }
    }

    private async Task StartAsync(bool webhook = true, bool worker = false, string? toolsets = null) {
        Directory.CreateDirectory(_tempDir);
        var rules = Path.Combine(_tempDir, "rules.json");
        await File.WriteAllTextAsync(rules, await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "workflow-rules.example.json")));
        SetEnv("HALOPSA_API_CATALOG", "off");
        SetEnv("HALOPSA_TOKEN_STORE_BACKEND", null);
        SetEnv("HALOPSA_CACHE", null);
        SetEnv("HALOPSA_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", "https://client.example/callback");
        SetEnv("HALOPSA_WEBHOOK_SECRET", webhook ? WebhookSecret : null);
        SetEnv("MCP_TOOLSETS", toolsets);
        SetEnv("MCP_ENABLED_TOOLS", null);
        SetEnv("HALOPSA_READ_ONLY", null);
        SetEnv(WorkflowOptions.EnabledEnv, worker ? "true" : null);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, worker ? "sk-test" : null);
        SetEnv(WorkflowOptions.ApiKeyEnv, null);
        SetEnv(WorkflowOptions.ProviderEnv, worker ? WorkflowOptions.OpenAiProvider : null);
        SetEnv(WorkflowOptions.ClientIdEnv, "workflow-app");
        SetEnv(WorkflowOptions.ClientSecretEnv, "workflow-secret");
        SetEnv(WorkflowOptions.RulesFileEnv, rules);
        SetEnv(WorkflowOptions.NoteOutcomeEnv, "7");
        SetEnv(WorkflowOptions.PollSecondsEnv, "300");

        var halo = new StubHttpHandler {
            Responder = req => req.RequestUri!.AbsolutePath switch {
                "/api/Tickets/42" => Json(new JsonObject { ["id"] = 42, ["summary"] = "VPN down", ["api_key"] = "secret-val" }),
                "/api/Client/10" => Json(new JsonObject { ["id"] = 10, ["name"] = "Example Corp", ["password"] = "hunter2" }),
                "/api/Asset/5" => Json(new JsonObject { ["id"] = 5, ["inventory_number"] = "LAP-5" }),
                "/api/KBArticle/101" => Json(new JsonObject { ["id"] = 101, ["name"] = "Reset VPN", ["resolution"] = "Reconnect" }),
                "/api/Team" => Json(new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "Service Desk" })),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
            }
        };

        _app = HttpHost.Build([], new AppConfig {
            AuthBaseUrl = "http://localhost",
            PublicBaseUrl = "http://localhost",
            HttpPort = 3000,
            HaloPsa = new HaloPsaSettings { Url = HaloUrl, ClientId = "halo-client", TokenStorePath = Path.Combine(_tempDir, "tokens.json") }
        }, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(halo)));
            builder.Services.AddSingleton<IWorkflowModelClient>(new FakeModel());
            builder.Services.AddSingleton<IMcpResourceNotifier>(_notifier);
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private static HttpResponseMessage Json(JsonNode node) =>
        new(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private void SetEnv(string name, string? value) {
        _priorEnv.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() {
        _client?.Dispose();
        if (_app is not null) {
            await _app.DisposeAsync();
        }
        foreach (var (name, value) in _priorEnv) {
            Environment.SetEnvironmentVariable(name, value);
        }
        TokenStoreRuntime.DisableDefaultFallback = _priorFallback;
        McpRuntime.HostMode = _priorMode;
        if (Directory.Exists(_tempDir)) {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private async Task<JsonElement> SendMcpAsync(string method, Dictionary<string, object>? parameters = null) {
        var bearer = (await _app!.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
            "halo_access", "halo_refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds())).AccessToken;
        var payloadParams = parameters is null ? new Dictionary<string, object>() : new Dictionary<string, object>(parameters);
        payloadParams["_meta"] = new Dictionary<string, object> {
            ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
            ["io.modelcontextprotocol/clientCapabilities"] = new { },
            ["io.modelcontextprotocol/clientInfo"] = new { name = "t", version = "0" }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent(JsonSerializer.Serialize(new {
                jsonrpc = "2.0", id = 1, method, @params = payloadParams
            }), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", method);
        if (parameters is not null && parameters.TryGetValue("uri", out var resourceUri) && resourceUri is string uri) {
            request.Headers.Add("Mcp-Name", uri);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..] ?? body;
        return JsonElement.Parse(data);
    }

    [Fact]
    public async Task Resources_and_templates_list_and_read_with_redaction() {
        await StartAsync(webhook: true, worker: true);

        var list = await SendMcpAsync("resources/list");
        var uris = list.GetProperty("result").GetProperty("resources").EnumerateArray()
            .Select(r => r.GetProperty("uri").GetString()!).ToArray();
        Assert.Contains(HaloPsaMcpResources.SchemaReferenceUri, uris);
        Assert.Contains(HaloPsaMcpResources.EventsInboxUri, uris);
        Assert.Contains(HaloPsaMcpResources.WorkflowProposalsUri, uris);

        var templates = await SendMcpAsync("resources/templates/list");
        var templateUris = templates.GetProperty("result").GetProperty("resourceTemplates").EnumerateArray()
            .Select(r => r.GetProperty("uriTemplate").GetString()!).ToArray();
        Assert.Contains(HaloPsaMcpResources.TicketTemplate, templateUris);
        Assert.Contains(HaloPsaMcpResources.ClientTemplate, templateUris);
        Assert.Contains(HaloPsaMcpResources.AssetTemplate, templateUris);
        Assert.Contains(HaloPsaMcpResources.KbArticleTemplate, templateUris);
        Assert.Contains(HaloPsaMcpResources.LookupTemplate, templateUris);
        Assert.Contains(HaloPsaMcpResources.SchemaErdTemplate, templateUris);

        var ticket = await SendMcpAsync("resources/read", new Dictionary<string, object> { ["uri"] = "halopsa://tickets/42" });
        var ticketText = ticket.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;
        Assert.Contains("VPN down", ticketText, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-val", ticketText, StringComparison.Ordinal);

        var clientRes = await SendMcpAsync("resources/read", new Dictionary<string, object> { ["uri"] = "halopsa://clients/10" });
        var clientText = clientRes.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;
        Assert.Contains("Example Corp", clientText, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", clientText, StringComparison.Ordinal);

        var assetRes = await SendMcpAsync("resources/read", new Dictionary<string, object> { ["uri"] = "halopsa://assets/5" });
        Assert.Contains("LAP-5", assetRes.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!, StringComparison.Ordinal);

        var kbRes = await SendMcpAsync("resources/read", new Dictionary<string, object> { ["uri"] = "halopsa://kb/101" });
        Assert.Contains("Reset VPN", kbRes.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!, StringComparison.Ordinal);

        var lookupRes = await SendMcpAsync("resources/read", new Dictionary<string, object> { ["uri"] = "halopsa://lookups/team" });
        Assert.Contains("Service Desk", lookupRes.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!, StringComparison.Ordinal);

        var erdRes = await SendMcpAsync("resources/read", new Dictionary<string, object> { ["uri"] = "halopsa://schema/erd/tickets" });
        Assert.Contains("erDiagram", erdRes.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resources_are_filtered_and_blocked_when_toolset_is_disabled() {
        await StartAsync(webhook: false, worker: false, toolsets: "core");

        var list = await SendMcpAsync("resources/list");
        Assert.Empty(list.GetProperty("result").GetProperty("resources").EnumerateArray());

        var templates = await SendMcpAsync("resources/templates/list");
        Assert.Empty(templates.GetProperty("result").GetProperty("resourceTemplates").EnumerateArray());

        var refused = await SendMcpAsync("resources/read", new Dictionary<string, object> { ["uri"] = "halopsa://tickets/42" });
        Assert.True(refused.TryGetProperty("error", out var error));
        Assert.Contains("not enabled", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Completions_rank_prefix_matches_and_respect_toolsets() {
        await StartAsync(webhook: true, worker: false);

        var lookupCompletion = await SendMcpAsync("completion/complete", new Dictionary<string, object> {
            ["ref"] = new Dictionary<string, object> { ["type"] = "ref/resource", ["uri"] = HaloPsaMcpResources.LookupTemplate },
            ["argument"] = new Dictionary<string, object> { ["name"] = "kind", ["value"] = "t" }
        });
        var values = lookupCompletion.GetProperty("result").GetProperty("completion").GetProperty("values")
            .EnumerateArray().Select(v => v.GetString()!).ToArray();
        Assert.Contains("team", values);
        Assert.Contains("ticket_type", values);
        Assert.True(Array.IndexOf(values, "team") < Array.IndexOf(values, "status"));

        var erdCompletion = await SendMcpAsync("completion/complete", new Dictionary<string, object> {
            ["ref"] = new Dictionary<string, object> { ["type"] = "ref/resource", ["uri"] = HaloPsaMcpResources.SchemaErdTemplate },
            ["argument"] = new Dictionary<string, object> { ["name"] = "domain", ["value"] = "tick" }
        });
        Assert.Equal(["tickets"], erdCompletion.GetProperty("result").GetProperty("completion").GetProperty("values")
            .EnumerateArray().Select(v => v.GetString()!).ToArray());

        var promptCompletion = await SendMcpAsync("completion/complete", new Dictionary<string, object> {
            ["ref"] = new Dictionary<string, object> { ["type"] = "ref/prompt", ["name"] = HaloPsaMcpPrompts.DraftReplyName },
            ["argument"] = new Dictionary<string, object> { ["name"] = "tone", ["value"] = "f" }
        });
        var tones = promptCompletion.GetProperty("result").GetProperty("completion").GetProperty("values")
            .EnumerateArray().Select(v => v.GetString()!).ToArray();
        Assert.Contains("friendly", tones);
        Assert.Contains("formal", tones);
    }

    [Fact]
    public async Task Webhook_delivery_notifies_subscribed_resource_uris() {
        await StartAsync(webhook: true, worker: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/halopsa") {
            Content = new StringContent(EventInboxContract.Delivery("wh-notify-1", objectId: 42), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("halopsa-mcp:" + WebhookSecret)));

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(HaloPsaMcpResources.EventsInboxUri, _notifier.Notified);
        Assert.Contains("halopsa://tickets/42", _notifier.Notified);
    }
}
