using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Hosting;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class McpToolsetHostTests : IAsyncLifetime {
    private const string HaloUrl = "https://tenant.halopsa.example";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-toolsets-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly ConcurrentQueue<HttpRequestMessage> _haloRequests = [];
    private readonly HashSet<string> _refusedPaths = [];
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private WebApplication? _app;
    private HttpClient _client = null!;
    private string _bearer = "";

    private async Task StartAsync(params (string Name, string? Value)[] env) {
        Directory.CreateDirectory(_tempDir);
        SetEnv("HALOPSA_API_CATALOG", "off");
        SetEnv("HALOPSA_TOKEN_STORE_BACKEND", null);
        SetEnv("HALOPSA_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", "https://client.example/callback");
        foreach (var name in new[] { "MCP_TOOLSETS", "MCP_ENABLED_TOOLS", "HALOPSA_READ_ONLY" }) {
            SetEnv(name, null);
        }
        foreach (var (name, value) in env) {
            SetEnv(name, value);
        }

        var halo = new StubHttpHandler {
            Responder = request => {
                _haloRequests.Enqueue(request);
                if (_refusedPaths.Contains(request.RequestUri!.AbsolutePath)) {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("""{"id":5,"status_id":2}""", Encoding.UTF8, "application/json")
                };
            }
        };
        _app = HttpHost.Build([], Config(), DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(halo)));
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _bearer = (await _app.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
            "halo_access", "halo_refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds())).AccessToken;
    }

    private AppConfig Config() => new() {
        AuthBaseUrl = "http://localhost",
        PublicBaseUrl = "http://localhost",
        HttpPort = 3000,
        HaloPsa = new HaloPsaSettings { Url = HaloUrl, ClientId = "halo-client", TokenStorePath = Path.Combine(_tempDir, "tokens.json") }
    };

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
        if (Directory.Exists(_tempDir)) {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private async Task<JsonElement> McpAsync(string method, string? tool = null, object? arguments = null) {
        var parameters = new Dictionary<string, object> {
            ["_meta"] = new Dictionary<string, object> {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new { },
                ["io.modelcontextprotocol/clientInfo"] = new { name = "t", version = "0" }
            }
        };
        if (tool is not null) {
            parameters["name"] = tool;
            parameters["arguments"] = arguments ?? new { };
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters }),
                Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", method);
        if (tool is not null) {
            request.Headers.Add("Mcp-Name", tool);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearer);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim())
            .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..] ?? body;
        return JsonElement.Parse(data).GetProperty("result");
    }

    private async Task<Dictionary<string, JsonElement>> ToolsAsync() =>
        (await McpAsync("tools/list")).GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);

    [Fact]
    public async Task Default_toolsets_list_everything_but_events_and_removed_tools() {
        await StartAsync();

        var tools = await ToolsAsync();

        Assert.Contains("halopsa_auth_status", tools.Keys);
        Assert.Contains("halopsa_list_lookups", tools.Keys);
        Assert.Contains("halopsa_download_attachment", tools.Keys);
        Assert.Contains("halopsa_db_catalog", tools.Keys);
        Assert.Contains("halopsa_list_invoices", tools.Keys);
        Assert.Contains("halopsa_list_quotes", tools.Keys);
        Assert.Contains("halopsa_list_projects", tools.Keys);
        Assert.DoesNotContain("halopsa_events_list", tools.Keys);
        Assert.DoesNotContain(McpToolsetsTests.RemovedTools, tools.ContainsKey);
        Assert.All(tools.Values, t => Assert.Contains(
            t.GetProperty("annotations").GetProperty("readOnlyHint").ValueKind, new[] { JsonValueKind.True, JsonValueKind.False }));
        var addAction = tools["halopsa_add_action"].GetProperty("annotations");
        Assert.False(addAction.GetProperty("readOnlyHint").GetBoolean());
        Assert.False(addAction.GetProperty("destructiveHint").GetBoolean());
        Assert.True(tools["halopsa_list_tickets"].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.Contains("ticket_id", tools["halopsa_add_action"].GetProperty("inputSchema").GetProperty("properties").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Tools_for_areas_HaloPsa_refuses_are_left_out_of_the_users_list() {
        _refusedPaths.UnionWith(["/api/Supplier", "/api/Quotation"]);
        await StartAsync();

        var result = await McpAsync("tools/list");

        var names = result.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.DoesNotContain("halopsa_list_suppliers", names);
        Assert.DoesNotContain("halopsa_create_quote", names);
        Assert.Contains("halopsa_list_invoices", names);
        Assert.Contains("halopsa_api_get", names);
        Assert.Equal("private", result.GetProperty("cacheScope").GetString());
    }

    [Fact]
    public async Task Opt_in_toolsets_and_enabled_tools_shape_the_list() {
        await StartAsync(("MCP_TOOLSETS", "core,billing"), ("MCP_ENABLED_TOOLS", "halopsa_auth_status,halopsa_list_invoices,halopsa_list_quotes"));

        var tools = await ToolsAsync();

        Assert.Equal(["halopsa_auth_status", "halopsa_list_invoices", "halopsa_list_quotes"], tools.Keys.Order(StringComparer.Ordinal));
        var refused = await McpAsync("tools/call", "halopsa_list_tickets");
        Assert.True(refused.GetProperty("isError").GetBoolean());
        Assert.Contains("not enabled", refused.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_only_mode_refuses_typed_writes_without_calling_HaloPsa() {
        await StartAsync(("HALOPSA_READ_ONLY", "true"));

        var result = await McpAsync("tools/call", "halopsa_add_action", new { ticket_id = 5, outcome_id = 3, note = "x" });

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("read-only", result.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(_haloRequests, r => r.RequestUri!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal));
        var read = await McpAsync("tools/call", "halopsa_get_ticket", new { id = 5 });
        Assert.False(read.TryGetProperty("isError", out var isError) && isError.GetBoolean());
    }

    [Fact]
    public async Task Tool_results_carry_risk_metadata() {
        await StartAsync(("HALOPSA_API_MAX_TIER", "side-effect"));

        var read = await McpAsync("tools/call", "halopsa_get_ticket", new { id = 5 });
        var write = await McpAsync("tools/call", "halopsa_add_action", new { ticket_id = 5, outcome_id = 3, note = "x", send_email = true });

        var readRisk = read.GetProperty("_meta").GetProperty("halopsa/risk");
        Assert.Equal("read", readRisk.GetProperty("tier").GetString());
        Assert.True(readRisk.GetProperty("read_only").GetBoolean());
        var writeRisk = write.GetProperty("_meta").GetProperty("halopsa/risk");
        Assert.Equal("side-effect", writeRisk.GetProperty("tier").GetString());
        Assert.Equal("halopsa", writeRisk.GetProperty("changes").GetString());
        Assert.False(writeRisk.GetProperty("read_only").GetBoolean());
        Assert.False(writeRisk.GetProperty("destructive").GetBoolean());
    }

    [Fact]
    public async Task Refused_calls_still_carry_risk_metadata() {
        await StartAsync(("HALOPSA_READ_ONLY", "true"));

        var refused = await McpAsync("tools/call", "halopsa_add_action", new { ticket_id = 5, outcome_id = 3, note = "x", send_email = true });
        var invalid = await McpAsync("tools/call", "halopsa_get_ticket", new { id = "abc" });

        Assert.True(refused.GetProperty("isError").GetBoolean());
        Assert.Equal("side-effect", refused.GetProperty("_meta").GetProperty("halopsa/risk").GetProperty("tier").GetString());
        Assert.True(invalid.GetProperty("isError").GetBoolean());
        Assert.Equal("read", invalid.GetProperty("_meta").GetProperty("halopsa/risk").GetProperty("tier").GetString());
    }

    [Theory]
    [InlineData("halopsa_get_ticket", "{}", "Invalid request: id is required.")]
    [InlineData("halopsa_get_ticket", """{"id":"abc"}""", "Invalid request: id must be an integer.")]
    [InlineData("halopsa_list_tickets", """{"open_only":"yes"}""", "Invalid request: open_only must be a boolean.")]
    [InlineData("halopsa_get_timesheet", """{"agent_id":5}""", "Invalid request: pass id, or date (agent_id defaults to the signed-in agent)")]
    public async Task Arguments_that_do_not_bind_are_refused_with_the_parameter_name(string tool, string arguments, string message) {
        await StartAsync();

        var result = await McpAsync("tools/call", tool, JsonElement.Parse(arguments));

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Equal(message, result.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.DoesNotContain(_haloRequests, r => r.RequestUri!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Numbers_sent_as_strings_still_bind() {
        await StartAsync();

        var result = await McpAsync("tools/call", "halopsa_get_ticket", new { id = "5" });

        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), result.ToString());
    }

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    public async Task Booleans_sent_as_strings_bind(string sent) {
        await StartAsync();

        var result = await McpAsync("tools/call", "halopsa_list_tickets", JsonElement.Parse($$"""{"open_only":"{{sent}}"}"""));

        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), result.ToString());
        Assert.Contains(_haloRequests, r => r.RequestUri!.AbsolutePath == "/api/Tickets"
            && r.RequestUri.Query.Contains("open_only=true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_timesheet_day_is_found_by_agent_and_date() {
        await StartAsync();

        var result = await McpAsync("tools/call", "halopsa_get_timesheet", new { agent_id = 7, date = "2026-03-02T00:00:00Z" });

        Assert.False(result.TryGetProperty("isError", out var isError) && isError.GetBoolean(), result.ToString());
        var request = Assert.Single(_haloRequests, r => r.RequestUri!.AbsolutePath.StartsWith("/api/Timesheet", StringComparison.Ordinal));
        Assert.Equal("/api/Timesheet/0", request.RequestUri!.AbsolutePath);
        Assert.Contains("agent_id=7", request.RequestUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invalid_toolset_stops_startup() {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(("MCP_TOOLSETS", "core,nope")));

        Assert.Contains("MCP_TOOLSETS", ex.Message, StringComparison.Ordinal);
    }
}
