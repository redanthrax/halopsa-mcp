using System.Net;
using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Metrics;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class HardeningTests : IDisposable {
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-hardening-" + Guid.NewGuid().ToString("N"));
    private readonly ClientRegistrationStore _clients;
    private readonly ServiceProvider _services;

    public HardeningTests() {
        Directory.CreateDirectory(_dir);
        var config = new AppConfig { AuthBaseUrl = "http://localhost", HaloPsa = new HaloPsaSettings { TokenStorePath = Path.Combine(_dir, "tokens.json") } };
        _clients = new ClientRegistrationStore(
            config, DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dir, "keys"))),
            NullLogger<ClientRegistrationStore>.Instance);
        _services = new ServiceCollection().AddSingleton(_clients).BuildServiceProvider();
    }

    [Fact]
    public void Caller_chosen_client_ids_and_bearers_do_not_get_their_own_rate_limit_bucket() {
        var plain = HostingSetup.ResolveOAuthPartitionKey(Request());
        var bogusClient = HostingSetup.ResolveOAuthPartitionKey(Request("?client_id=" + Guid.NewGuid()));
        var bearer = Request();
        bearer.Request.Headers.Authorization = "Bearer " + Guid.NewGuid();

        Assert.Equal("ip:203.0.113.7", plain);
        Assert.Equal(plain, bogusClient);
        Assert.Equal(plain, HostingSetup.ResolveOAuthPartitionKey(bearer));
    }

    [Fact]
    public async Task A_registered_client_id_gets_its_own_bucket_per_ip() {
        await _clients.AddAsync(new RegisteredClient {
            ClientId = "registered", RedirectUris = ["https://claude.ai/api/mcp/auth_callback"], CreatedAt = 1
        });

        Assert.Equal("ip:203.0.113.7|cid:registered", HostingSetup.ResolveOAuthPartitionKey(Request("?client_id=registered")));
    }

    [Theory]
    [InlineData(null, "Bearer anything", false)]
    [InlineData("s3cret", "Bearer wrong", false)]
    [InlineData("s3cret", "", false)]
    [InlineData("s3cret", "Bearer s3cret", true)]
    public void Metrics_require_the_configured_token(string? token, string header, bool expected) {
        Environment.SetEnvironmentVariable("MCP_METRICS_TOKEN", token);
        try {
            var ctx = Request();
            ctx.Request.Headers.Authorization = header;
            Assert.Equal(expected, MetricsEndpoint.IsAuthorized(ctx));
        } finally {
            Environment.SetEnvironmentVariable("MCP_METRICS_TOKEN", null);
        }
    }

    [Theory]
    [InlineData("/api/Users?search=jane@client.example", "/api/Users")]
    [InlineData("/api/Tickets\r\nFAKE LOG LINE", "/api/TicketsFAKE LOG LINE")]
    public void Logged_endpoints_drop_the_query_string_and_line_breaks(string endpoint, string expected) {
        Assert.Equal(expected, LogValue.Path(endpoint));
    }

    private DefaultHttpContext Request(string query = "") {
        var ctx = new DefaultHttpContext { RequestServices = _services };
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.7");
        ctx.Request.QueryString = new QueryString(query);
        return ctx;
    }

    public void Dispose() {
        _services.Dispose();
        _clients.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
