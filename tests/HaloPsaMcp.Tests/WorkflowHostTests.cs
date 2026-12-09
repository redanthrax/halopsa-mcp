using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.Hosting;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Workflow;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class WorkflowHostTests : IAsyncLifetime {
    private const string HaloUrl = "https://tenant.halopsa.example";
    private const string WebhookSecret = "webhook-test-secret";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-workflow-host-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private WebApplication? _app;
    private HttpClient _client = null!;

    private async Task StartAsync(bool worker, string? toolsets = null) {
        Directory.CreateDirectory(_tempDir);
        var rules = Path.Combine(_tempDir, "rules.json");
        await File.WriteAllTextAsync(rules, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "workflow-rules.example.json")));
        SetEnv("HALOPSA_API_CATALOG", "off");
        SetEnv("HALOPSA_TOKEN_STORE_BACKEND", null);
        SetEnv("HALOPSA_CACHE", null);
        SetEnv("HALOPSA_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", "https://client.example/callback");
        SetEnv("HALOPSA_WEBHOOK_SECRET", WebhookSecret);
        SetEnv("MCP_TOOLSETS", toolsets);
        SetEnv("MCP_ENABLED_TOOLS", null);
        SetEnv("HALOPSA_READ_ONLY", null);
        SetEnv("HALOPSA_WEBHOOK_USERNAME", null);
        SetEnv(WorkflowOptions.EnabledEnv, worker ? "true" : null);
        SetEnv(WorkflowOptions.ApiKeyEnv, worker ? "sk-test-not-used" : null);
        SetEnv(WorkflowOptions.ApiKeyEnv + "_FILE", null);
        SetEnv(WorkflowOptions.ClientIdEnv, "workflow-app");
        SetEnv(WorkflowOptions.ClientSecretEnv, "workflow-secret");
        SetEnv(WorkflowOptions.RulesFileEnv, rules);
        SetEnv(WorkflowOptions.NoteOutcomeEnv, "7");
        SetEnv(WorkflowOptions.PollSecondsEnv, "300");

        var halo = new StubHttpHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound) };
        _app = HttpHost.Build([], new AppConfig {
            AuthBaseUrl = "http://localhost",
            PublicBaseUrl = "http://localhost",
            HttpPort = 3000,
            HaloPsa = new HaloPsaSettings { Url = HaloUrl, ClientId = "halo-client", TokenStorePath = Path.Combine(_tempDir, "tokens.json") }
        }, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(halo)));
            builder.Services.AddSingleton<IWorkflowModelClient>(new FakeModel());
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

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

    private async Task<string[]> ToolNamesAsync() {
        var bearer = (await _app!.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
            "halo_access", "halo_refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds())).AccessToken;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent(JsonSerializer.Serialize(new {
                jsonrpc = "2.0", id = 1, method = "tools/list", @params = new Dictionary<string, object> {
                    ["_meta"] = new Dictionary<string, object> {
                        ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                        ["io.modelcontextprotocol/clientCapabilities"] = new { },
                        ["io.modelcontextprotocol/clientInfo"] = new { name = "t", version = "0" }
                    }
                }
            }), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", "tools/list");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..] ?? body;
        return [.. JsonElement.Parse(data).GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!)];
    }

    [Fact]
    public async Task With_a_key_the_worker_runs_and_the_workflow_toolset_is_on_by_default() {
        await StartAsync(worker: true);

        var tools = await ToolNamesAsync();

        Assert.Contains("halopsa_workflow_proposals_list", tools);
        Assert.Contains("halopsa_workflow_proposal_approve", tools);
        Assert.True(_app!.Services.GetRequiredService<WorkflowOptions>().Enabled);
        Assert.Contains(_app.Services.GetServices<IHostedService>(), s => s is WorkflowWorker);
    }

    [Fact]
    public async Task Without_a_key_there_is_no_worker_and_no_workflow_tools() {
        await StartAsync(worker: false);

        var tools = await ToolNamesAsync();

        Assert.DoesNotContain(tools, t => t.StartsWith("halopsa_workflow_", StringComparison.Ordinal));
        Assert.DoesNotContain(_app!.Services.GetServices<IHostedService>(), s => s is WorkflowWorker);
    }

    [Fact]
    public async Task The_worker_keeps_the_inbox_filling_when_the_events_toolset_is_off() {
        await StartAsync(worker: true, toolsets: "core");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/halopsa") {
            Content = new StringContent(EventInboxContract.Delivery("wf-1"), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("halopsa-mcp:" + WebhookSecret)));

        using var response = await _client.SendAsync(request);
        var page = await _app!.Services.GetRequiredService<IEventInbox>().ListAsync(
            HaloPsaReadCache.TenantKey(_app.Services.GetRequiredService<HaloPsaConfig>()),
            new EventQuery(null, null, new HashSet<EventStatus> { EventStatus.New, EventStatus.Claimed, EventStatus.Completed }, 10),
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Single(page.Entries);
    }
}
