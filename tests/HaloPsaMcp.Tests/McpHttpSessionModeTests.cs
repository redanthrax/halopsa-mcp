using System.ComponentModel;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("TokenStoreRuntime")]
public sealed class McpHttpSessionModeTests : IAsyncLifetime {
    private readonly string? _priorStateless = Environment.GetEnvironmentVariable("MCP_HTTP_STATELESS");
    private readonly string? _priorBackend = Environment.GetEnvironmentVariable("HALOPSA_TOKEN_STORE_BACKEND");
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-session-" + Guid.NewGuid().ToString("N"));
    private WebApplication? _app;

    [McpServerToolType]
    internal sealed class PingTools {
        [McpServerTool(Name = "ping"), Description("ping")]
        public static string Ping() => "pong";
    }

    public Task InitializeAsync() {
        Directory.CreateDirectory(_tempDir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() {
        if (_app is not null) {
            await _app.DisposeAsync();
        }
        Environment.SetEnvironmentVariable("MCP_HTTP_STATELESS", _priorStateless);
        Environment.SetEnvironmentVariable("HALOPSA_TOKEN_STORE_BACKEND", _priorBackend);
        Directory.Delete(_tempDir, recursive: true);
    }

    private async Task<HttpClient> StartAsync(string? stateless) {
        Environment.SetEnvironmentVariable("MCP_HTTP_STATELESS", stateless);
        Environment.SetEnvironmentVariable("HALOPSA_TOKEN_STORE_BACKEND", "file");

        var config = new AppConfig {
            AuthBaseUrl = "http://localhost:3000",
            PublicBaseUrl = "http://localhost:3000",
            HttpPort = 3000,
            HaloPsa = new HaloPsaSettings {
                Url = "https://test.halopsa.com",
                ClientId = "test-client",
                TokenStorePath = Path.Combine(_tempDir, "tokens.json")
            }
        };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton<ITokenStore>(new FileTokenStore(
            config, DataProtectionProvider.Create("HaloPsaMcp.Tests"), NullLogger<FileTokenStore>.Instance));
        builder.Services.AddMcpServer()
            .WithHttpTransport(McpHttpTransportConfiguration.Configure)
            .WithTools<PingTools>();

        _app = builder.Build();
        _app.MapMcp("/mcp");
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string json, string? protocolVersion = null, string? method = null, string? name = null) {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (protocolVersion is not null) {
            request.Headers.Add("MCP-Protocol-Version", protocolVersion);
        }
        if (method is not null) {
            request.Headers.Add("Mcp-Method", method);
        }
        if (name is not null) {
            request.Headers.Add("Mcp-Name", name);
        }
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadJsonRpcAsync(HttpResponseMessage response) {
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n')
            .Select(l => l.Trim())
            .LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?["data:".Length..]
            ?? body;
        return JsonElement.Parse(data);
    }

    [Fact]
    public async Task Initialize_handshake_clients_get_a_session_by_default() {
        var client = await StartAsync(stateless: null);

        using var response = await PostAsync(client,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"0"}}}""");

        Assert.True(response.Headers.Contains("Mcp-Session-Id"));
        Assert.True((await ReadJsonRpcAsync(response)).TryGetProperty("result", out _));
    }

    [Fact]
    public async Task Clients_on_the_2026_07_28_revision_are_served_by_default() {
        var client = await StartAsync(stateless: null);

        using var response = await PostAsync(client,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"ping","arguments":{},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"t","version":"0"}}}}""",
            protocolVersion: "2026-07-28",
            method: "tools/call",
            name: "ping");

        var message = await ReadJsonRpcAsync(response);
        Assert.False(message.TryGetProperty("error", out var error), error.ToString());
        Assert.Equal("pong", message.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Stateless_mode_issues_no_session() {
        var client = await StartAsync(stateless: "1");

        using var response = await PostAsync(client,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"t","version":"0"}}}""");

        Assert.False(response.Headers.Contains("Mcp-Session-Id"));
    }
}
