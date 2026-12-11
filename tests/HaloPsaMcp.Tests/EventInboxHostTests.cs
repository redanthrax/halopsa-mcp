using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.Hosting;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class EventInboxHostTests : IAsyncLifetime {
    private const string HaloUrl = "https://tenant.halopsa.example";
    private const string WebhookSecret = "webhook-test-secret";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-events-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly bool _priorFallback = TokenStoreRuntime.DisableDefaultFallback;
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;
    private readonly ManualTimeProvider _clock = new();
    private WebApplication? _app;
    private HttpClient _client = null!;

    private async Task StartAsync(IEventInbox? inbox = null, params (string Name, string? Value)[] env) {
        Directory.CreateDirectory(_tempDir);
        SetEnv("HALOPSA_API_CATALOG", "off");
        SetEnv("HALOPSA_TOKEN_STORE_BACKEND", null);
        SetEnv("HALOPSA_CACHE", null);
        SetEnv("HALOPSA_DPKEY_DIR", Path.Combine(_tempDir, "dp-keys"));
        SetEnv("MCP_HTTP_STATELESS", null);
        SetEnv("MCP_ALLOW_OPEN_DCR", "1");
        SetEnv("MCP_DCR_INITIAL_ACCESS_TOKEN", null);
        SetEnv("MCP_DCR_ALLOWED_REDIRECT_URIS", "https://client.example/callback");
        SetEnv("HALOPSA_WEBHOOK_SECRET", WebhookSecret);
        foreach (var name in new[] { "MCP_TOOLSETS", "MCP_ENABLED_TOOLS", "HALOPSA_READ_ONLY", "HALOPSA_WEBHOOK_USERNAME" }) {
            SetEnv(name, null);
        }
        foreach (var (name, value) in env) {
            SetEnv(name, value);
        }

        var halo = new StubHttpHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound) };
        _app = HttpHost.Build([], new AppConfig {
            AuthBaseUrl = "http://localhost",
            PublicBaseUrl = "http://localhost",
            HttpPort = 3000,
            HaloPsa = new HaloPsaSettings { Url = HaloUrl, ClientId = "halo-client", TokenStorePath = Path.Combine(_tempDir, "tokens.json") }
        }, DateTime.UtcNow, "text", builder => {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IHttpClientFactory>(new SingleHttpClientFactory(new HttpClient(halo)));
            builder.Services.AddSingleton<TimeProvider>(_clock);
            if (inbox is not null) {
                builder.Services.AddSingleton(inbox);
            }
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private async Task<string> BearerAsync() =>
        (await _app!.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
            "halo_access", "halo_refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds())).AccessToken;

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

    private Task<HttpResponseMessage> PostWebhookAsync(string json) {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/halopsa") {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("halopsa-mcp:" + WebhookSecret)));
        return _client.SendAsync(request);
    }

    private async Task<JsonElement> McpAsync(string bearer, string method, string? tool = null, object? arguments = null) {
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
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').Select(l => l.Trim())
            .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..] ?? body;
        return JsonElement.Parse(data).GetProperty("result");
    }

    private static string Text(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    private static bool IsError(JsonElement result) => result.TryGetProperty("isError", out var e) && e.GetBoolean();

    private async Task<JsonElement> CallAsync(string bearer, string tool, object? arguments = null) {
        var result = await McpAsync(bearer, "tools/call", tool, arguments);
        Assert.False(IsError(result), Text(result));
        return JsonElement.Parse(Text(result));
    }

    private async Task<string[]> ToolNamesAsync(string bearer) =>
        [.. (await McpAsync(bearer, "tools/list")).GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!)];

    [Fact]
    public async Task A_webhook_delivery_reaches_events_list_over_mcp_as_ids_only() {
        await StartAsync();
        var bearer = await BearerAsync();

        using var first = await PostWebhookAsync(EventInboxContract.Delivery("e2e-1"));
        using var retry = await PostWebhookAsync(EventInboxContract.Delivery("e2e-1"));
        _clock.Advance(TimeSpan.FromSeconds(1));
        using var client = await PostWebhookAsync(EventInboxContract.Delivery("e2e-2", "client updated", 70, """{"ticket_id":[11]}"""));
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, retry.StatusCode);

        var tools = await ToolNamesAsync(bearer);
        Assert.Contains("halopsa_events_list", tools);
        var listResult = await McpAsync(bearer, "tools/call", "halopsa_events_list");
        var text = Text(listResult);
        var list = JsonElement.Parse(text);

        Assert.Equal(HaloPsaMcpTools.EventsUntrustedNotice, list.GetProperty("untrusted_data_notice").GetString());
        Assert.Equal("oldest_first", list.GetProperty("order").GetString());
        var events = list.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(2, events.Count);
        Assert.Equal("ticket", events[0].GetProperty("record_type").GetString());
        Assert.Equal(24211, events[0].GetProperty("record_id").GetInt32());
        Assert.Equal("halopsa_get_ticket", events[0].GetProperty("read_with").GetProperty("tool").GetString());
        Assert.Equal(24211, events[0].GetProperty("read_with").GetProperty("arguments").GetProperty("id").GetInt32());
        Assert.Equal("new", events[0].GetProperty("status").GetString());
        Assert.Equal("halopsa_get_client", events[1].GetProperty("read_with").GetProperty("tool").GetString());
        Assert.Equal(11, events[1].GetProperty("related_ticket_ids")[0].GetInt32());
        Assert.DoesNotContain("MARKER", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Somebody", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Claim_and_complete_over_mcp_refuse_another_session_and_label_the_note() {
        await StartAsync();
        var alice = await BearerAsync();
        var bob = await BearerAsync();
        using var delivered = await PostWebhookAsync(EventInboxContract.Delivery("claim-1"));
        var id = (await CallAsync(alice, "halopsa_events_list")).GetProperty("events")[0].GetProperty("id").GetString();

        var claimed = await CallAsync(alice, "halopsa_events_claim", new { id });
        var refused = await McpAsync(bob, "tools/call", "halopsa_events_claim", new { id });
        var refusedComplete = await McpAsync(bob, "tools/call", "halopsa_events_complete", new { id });
        var tooLong = await McpAsync(alice, "tools/call", "halopsa_events_complete", new { id, note = new string('x', 501) });
        var completed = await CallAsync(alice, "halopsa_events_complete", new { id, note = "Re-read the ticket; nothing to do" });

        Assert.Equal("claimed", claimed.GetProperty("result").GetString());
        var claimer = claimed.GetProperty("event").GetProperty("claimed_by").GetString();
        Assert.StartsWith("session:", claimer, StringComparison.Ordinal);
        Assert.True(claimed.GetProperty("event").TryGetProperty("claim_expires_at", out _));
        Assert.True(IsError(refused));
        Assert.Contains($"claimed by {claimer}", Text(refused), StringComparison.Ordinal);
        Assert.True(IsError(refusedComplete));
        Assert.True(IsError(tooLong));
        Assert.Contains("500", Text(tooLong), StringComparison.Ordinal);
        Assert.Equal("completed", completed.GetProperty("result").GetString());
        Assert.NotNull(completed.GetProperty("untrusted_data_notice").GetString());
        var note = completed.GetProperty("event").GetProperty("note");
        Assert.True(note.GetProperty("caller_provided").GetBoolean());
        Assert.Equal("Re-read the ticket; nothing to do", note.GetProperty("text").GetString());
        Assert.Equal(0, (await CallAsync(alice, "halopsa_events_list")).GetProperty("count").GetInt32());
        var all = await CallAsync(alice, "halopsa_events_list", new { status = "completed" });
        Assert.Equal(id, all.GetProperty("events")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Events_list_filters_and_rejects_bad_input() {
        await StartAsync();
        var bearer = await BearerAsync();
        (await PostWebhookAsync(EventInboxContract.Delivery("f-1", objectId: 1))).Dispose();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var since = _clock.GetUtcNow();
        (await PostWebhookAsync(EventInboxContract.Delivery("f-2", "asset updated", 2, "{}"))).Dispose();
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await PostWebhookAsync(EventInboxContract.Delivery("f-3", objectId: 3))).Dispose();

        static int[] Ids(JsonElement list) => [.. list.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("record_id").GetInt32())];

        var all = Ids(await CallAsync(bearer, "halopsa_events_list"));
        var assets = Ids(await CallAsync(bearer, "halopsa_events_list", new { type = "asset" }));
        var recent = Ids(await CallAsync(bearer, "halopsa_events_list", new { since = since.ToString("O") }));
        Assert.Equal([1, 2, 3], all);
        Assert.Equal([2], assets);
        Assert.Equal([2, 3], recent);
        var page = await CallAsync(bearer, "halopsa_events_list", new { limit = 1 });
        Assert.Equal([1], Ids(page));
        Assert.True(page.GetProperty("more_available").GetBoolean());
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "halopsa_events_list", new { type = "invoice" })));
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "halopsa_events_list", new { status = "done" })));
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "halopsa_events_list", new { since = "yesterday" })));
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "halopsa_events_list", new { limit = 0 })));
        Assert.True(IsError(await McpAsync(bearer, "tools/call", "halopsa_events_claim", new { id = "ticket-1" })));
    }

    [Fact]
    public async Task Read_only_mode_still_allows_claim_and_complete() {
        await StartAsync(env: [("HALOPSA_READ_ONLY", "true")]);
        var bearer = await BearerAsync();
        using var delivered = await PostWebhookAsync(EventInboxContract.Delivery("ro-1"));
        var id = (await CallAsync(bearer, "halopsa_events_list")).GetProperty("events")[0].GetProperty("id").GetString();

        Assert.Equal("claimed", (await CallAsync(bearer, "halopsa_events_claim", new { id })).GetProperty("result").GetString());
        Assert.Equal("completed", (await CallAsync(bearer, "halopsa_events_complete", new { id })).GetProperty("result").GetString());
    }

    [Fact]
    public async Task Without_the_webhook_secret_events_are_opt_in_and_explain_the_setup() {
        await StartAsync(env: [("HALOPSA_WEBHOOK_SECRET", null)]);
        var bearer = await BearerAsync();

        Assert.DoesNotContain("halopsa_events_list", await ToolNamesAsync(bearer));
        await _app!.DisposeAsync();
        _app = null;

        await StartAsync(env: [("HALOPSA_WEBHOOK_SECRET", null), ("MCP_TOOLSETS", "default,events")]);
        bearer = await BearerAsync();
        var result = await CallAsync(bearer, "halopsa_events_list");

        Assert.False(result.GetProperty("configured").GetBoolean());
        Assert.Contains("HALOPSA_WEBHOOK_SECRET", result.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains("halopsa_setup_cache_webhook", result.GetProperty("next_step").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_inbox_still_acknowledges_the_delivery_and_evicts_the_cache() {
        await StartAsync(new ThrowingEventInbox());
        var cache = _app!.Services.GetRequiredService<HaloPsaReadCache>();
        var tenant = HaloPsaReadCache.TenantKey(_app.Services.GetRequiredService<HaloPsaConfig>());
        var fetches = 0;
        Task<int> ReadTicket() => cache.GetOrFetchAsync(tenant, "session-1", HaloPsaCacheTier.Reference,
            "GET /api/Tickets/24211", "", [HaloPsaCacheTags.Ticket(24211)], _ => Task.FromResult(++fetches), CancellationToken.None);
        await ReadTicket();

        using var response = await PostWebhookAsync(EventInboxContract.Delivery("fail-1"));
        await ReadTicket();

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(2, fetches);
        Assert.Equal(1, _app.Services.GetRequiredService<EventInboxMetrics>().Failed);
    }

    [Fact]
    public async Task An_oversized_delivery_is_acknowledged_evicts_tenant_wide_and_skips_the_inbox() {
        await StartAsync();
        var cache = _app!.Services.GetRequiredService<HaloPsaReadCache>();
        var tenant = HaloPsaReadCache.TenantKey(_app.Services.GetRequiredService<HaloPsaConfig>());
        var fetches = 0;
        Task<int> ReadClient() => cache.GetOrFetchAsync(tenant, "session-1", HaloPsaCacheTier.Entity,
            "GET /api/Client/99", "", [HaloPsaCacheTags.Client(99)], _ => Task.FromResult(++fetches), CancellationToken.None);
        await ReadClient();

        var items = Enumerable.Range(1, HaloPsaWebhookEndpoint.MaxItemsPerDelivery + 1)
            .Select(i => EventInboxContract.Delivery("big-" + i, objectId: i));
        using var response = await PostWebhookAsync("[" + string.Join(",", items) + "]");
        await ReadClient();

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(2, fetches);
        Assert.Empty(await EventInboxContract.ListAsync(_app.Services.GetRequiredService<IEventInbox>(), EventInboxContract.All, tenant));
    }

    [Fact]
    public async Task Deliveries_are_not_kept_when_the_events_toolset_is_off() {
        await StartAsync(env: [("MCP_TOOLSETS", "core")]);

        using var response = await PostWebhookAsync(EventInboxContract.Delivery("off-1"));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var tenant = HaloPsaReadCache.TenantKey(_app!.Services.GetRequiredService<HaloPsaConfig>());
        Assert.Empty(await EventInboxContract.ListAsync(_app.Services.GetRequiredService<IEventInbox>(), EventInboxContract.All, tenant));
    }
}
