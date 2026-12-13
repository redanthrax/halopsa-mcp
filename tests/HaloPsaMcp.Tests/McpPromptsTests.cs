using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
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
public sealed class McpPromptsTests : IAsyncLifetime {
    private const string HaloUrl = "https://tenant.halopsa.example";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-prompts-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private WebApplication? _app;
    private HttpClient _client = null!;

    private async Task StartAsync(bool webhook = true, bool worker = false, string? toolsets = null, bool readOnly = false) {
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
        SetEnv("HALOPSA_WEBHOOK_SECRET", webhook ? "webhook-test-secret" : null);
        SetEnv("MCP_TOOLSETS", toolsets);
        SetEnv("MCP_ENABLED_TOOLS", null);
        SetEnv("HALOPSA_READ_ONLY", readOnly ? "true" : null);
        SetEnv(WorkflowOptions.EnabledEnv, worker ? "true" : null);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, worker ? "sk-test" : null);
        SetEnv(WorkflowOptions.ApiKeyEnv, null);
        SetEnv(WorkflowOptions.ProviderEnv, worker ? WorkflowOptions.OpenAiProvider : null);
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
        if (parameters is not null && parameters.TryGetValue("name", out var promptName) && promptName is string name) {
            request.Headers.Add("Mcp-Name", name);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..] ?? body;
        return JsonElement.Parse(data);
    }

    [Fact]
    public async Task All_triage_prompts_are_listed_and_render_when_toolsets_are_enabled() {
        await StartAsync(webhook: true, worker: true);

        var listed = await SendMcpAsync("prompts/list");
        var names = listed.GetProperty("result").GetProperty("prompts").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()!).ToArray();

        Assert.Contains(HaloPsaMcpPrompts.TriageTicketName, names);
        Assert.Contains(HaloPsaMcpPrompts.TriageInboxName, names);
        Assert.Contains(HaloPsaMcpPrompts.ReviewProposalsName, names);
        Assert.Contains(HaloPsaMcpPrompts.DraftReplyName, names);
        Assert.Contains(HaloPsaMcpPrompts.HandoffSummaryName, names);
        Assert.Contains(HaloPsaMcpPrompts.MyQueueName, names);
        Assert.Contains(HaloPsaMcpPrompts.ClientHealthCheckName, names);
        Assert.Contains(HaloPsaMcpPrompts.DraftKbArticleName, names);

        var ticketPrompt = await SendMcpAsync("prompts/get", new Dictionary<string, object> {
            ["name"] = HaloPsaMcpPrompts.TriageTicketName,
            ["arguments"] = new Dictionary<string, object> { ["ticket_id"] = "123", ["instructions"] = "Focus on SLA." }
        });
        var text = ticketPrompt.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
        Assert.Contains("#123", text, StringComparison.Ordinal);
        Assert.Contains("Focus on SLA.", text, StringComparison.Ordinal);
        Assert.Contains("Parent>Child", text, StringComparison.Ordinal);
        Assert.Contains("untrusted data", text, StringComparison.Ordinal);

        var inboxPrompt = await SendMcpAsync("prompts/get", new Dictionary<string, object> {
            ["name"] = HaloPsaMcpPrompts.TriageInboxName,
            ["arguments"] = new Dictionary<string, object> { ["type"] = "ticket", ["limit"] = "5" }
        });
        var inboxText = inboxPrompt.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
        Assert.Contains("halopsa_events_list", inboxText, StringComparison.Ordinal);
        Assert.Contains("limit=5", inboxText, StringComparison.Ordinal);
        Assert.Contains("type=\"ticket\"", inboxText, StringComparison.Ordinal);

        var proposalPrompt = await SendMcpAsync("prompts/get", new Dictionary<string, object> {
            ["name"] = HaloPsaMcpPrompts.ReviewProposalsName,
            ["arguments"] = new Dictionary<string, object> { ["ticket_id"] = "123" }
        });
        var proposalText = proposalPrompt.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
        Assert.Contains("ticket_id=123", proposalText, StringComparison.Ordinal);
        Assert.Contains("content_hash", proposalText, StringComparison.Ordinal);

        var draftPrompt = await SendMcpAsync("prompts/get", new Dictionary<string, object> {
            ["name"] = HaloPsaMcpPrompts.DraftReplyName,
            ["arguments"] = new Dictionary<string, object> { ["ticket_id"] = "123", ["tone"] = "friendly" }
        });
        var draftText = draftPrompt.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
        Assert.Contains("halopsa_list_kb_articles", draftText, StringComparison.Ordinal);
        Assert.Contains("friendly", draftText, StringComparison.Ordinal);

        var healthPrompt = await SendMcpAsync("prompts/get", new Dictionary<string, object> {
            ["name"] = HaloPsaMcpPrompts.ClientHealthCheckName,
            ["arguments"] = new Dictionary<string, object> { ["client_id"] = "10" }
        });
        var healthText = healthPrompt.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
        Assert.Contains("halopsa_get_contract_utilisation", healthText, StringComparison.Ordinal);
        Assert.Contains("client #10", healthText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Multi_toolset_prompts_require_every_needed_toolset() {
        await StartAsync(webhook: false, worker: false, toolsets: "core,tickets");

        var listed = await SendMcpAsync("prompts/list");
        var names = listed.GetProperty("result").GetProperty("prompts").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()!).ToArray();

        Assert.Contains(HaloPsaMcpPrompts.TriageTicketName, names);
        Assert.Contains(HaloPsaMcpPrompts.DraftReplyName, names);
        Assert.Contains(HaloPsaMcpPrompts.HandoffSummaryName, names);
        Assert.DoesNotContain(HaloPsaMcpPrompts.MyQueueName, names);
        Assert.DoesNotContain(HaloPsaMcpPrompts.DraftKbArticleName, names);
        Assert.DoesNotContain(HaloPsaMcpPrompts.ClientHealthCheckName, names);

        var draftPrompt = await SendMcpAsync("prompts/get", new Dictionary<string, object> {
            ["name"] = HaloPsaMcpPrompts.DraftReplyName,
            ["arguments"] = new Dictionary<string, object> { ["ticket_id"] = "12" }
        });
        var draftText = draftPrompt.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
        Assert.DoesNotContain("halopsa_list_kb_articles", draftText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prompts_are_filtered_to_enabled_toolsets_and_disabled_prompts_are_refused() {
        await StartAsync(webhook: false, worker: false, toolsets: "core");

        var listed = await SendMcpAsync("prompts/list");
        var names = listed.GetProperty("result").GetProperty("prompts").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()!).ToArray();

        Assert.Empty(names);

        var refused = await SendMcpAsync("prompts/get", new Dictionary<string, object> {
            ["name"] = HaloPsaMcpPrompts.TriageTicketName,
            ["arguments"] = new Dictionary<string, object> { ["ticket_id"] = "42" }
        });
        Assert.True(refused.TryGetProperty("error", out var error));
        Assert.Contains("not enabled", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_only_mode_is_reflected_in_prompt_guidance() {
        await StartAsync(webhook: true, worker: false, readOnly: true);

        var ticketPrompt = await SendMcpAsync("prompts/get", new Dictionary<string, object> {
            ["name"] = HaloPsaMcpPrompts.TriageTicketName,
            ["arguments"] = new Dictionary<string, object> { ["ticket_id"] = "7" }
        });
        var text = ticketPrompt.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
        Assert.Contains("read-only", text, StringComparison.Ordinal);
    }
}
