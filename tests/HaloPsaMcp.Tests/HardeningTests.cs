using HaloPsaMcp.Modules.HaloPsa.RawApi;
using System.Text.Json.Nodes;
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

    [Fact]
    public async Task Clients_that_never_signed_in_are_evicted_first() {
        await _clients.AddAsync(Client("signed-in", 1));
        _clients.MarkSignedIn("signed-in");
        for (var i = 0; i < 999; i++) {
            Assert.True(await _clients.AddAsync(Client("idle" + i, 2)));
        }

        Assert.True(await _clients.AddAsync(Client("new", 3)));

        Assert.True(_clients.Contains("signed-in"));
        Assert.True(_clients.Contains("new"));
        Assert.Equal(1000, _clients.Count);
    }

    private static RegisteredClient Client(string id, int age) {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + age;
        return new() { ClientId = id, RedirectUris = ["https://claude.ai/api/mcp/auth_callback"], CreatedAt = now, LastUsedAt = now };
    }

    [Fact]
    public void Query_rows_mask_text_in_secret_columns_without_changing_the_cached_rows() {
        var rows = new List<Dictionary<string, object>> {
            new() { ["ATeamviewerPassword"] = "hunter2", ["ACTokenExpiry"] = "2026-01-01", ["password_resets"] = 4, ["Aareadesc"] = "Client" }
        };

        var masked = Assert.Single(ApiRedactor.RedactRows(rows));

        Assert.Equal(ApiRedactor.Mask, masked["ATeamviewerPassword"]);
        Assert.Equal("2026-01-01", masked["ACTokenExpiry"]);
        Assert.Equal(4, masked["password_resets"]);
        Assert.Equal("Client", masked["Aareadesc"]);
        Assert.Equal("hunter2", rows[0]["ATeamviewerPassword"]);
    }

    [Fact]
    public void A_send_flag_is_found_at_any_depth() {
        var body = JsonNode.Parse("""[{"id":1,"actions":[{"details":{"sendemail":true}}]}]""");

        Assert.Equal("sendemail", ApiBodyFlags.FindRaisingFlag(body, ["sendemail"]));
        Assert.Null(ApiBodyFlags.FindRaisingFlag(JsonNode.Parse("""{"a":{"sendemail":false}}"""), ["sendemail"]));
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
