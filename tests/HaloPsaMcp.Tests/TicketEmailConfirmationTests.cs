using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Server;
using Wolverine;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class TicketEmailConfirmationTests : IAsyncLifetime {
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-email-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _posts = [];
    private readonly TokenStoreRuntimeTestReset.Scope _fallback = TokenStoreRuntimeTestReset.Scope.WithDefaultFallbackEnabled();
    private AppConfig _config = null!;
    private IHost _host = null!;

    public async Task InitializeAsync() {
        Directory.CreateDirectory(_tempDir);
        _config = new AppConfig {
            AuthBaseUrl = "http://localhost:3000",
            PublicBaseUrl = "http://localhost:3000",
            HttpPort = 3000,
            HaloPsa = new HaloPsaSettings {
                Url = "https://test.halopsa.com", ClientId = "test-client", TokenStorePath = Path.Combine(_tempDir, "tokens.json")
            }
        };
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(_config);
        builder.Services.AddAllModules(builder.Configuration);
        builder.Services.AddHttpClient("halopsa").ConfigurePrimaryHttpMessageHandler(() => new StubHttpHandler { Responder = Respond });
        builder.UseWolverine(WolverineConfiguration.Configure);
        _host = builder.Build();
        await _host.StartAsync();
        await _host.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
            "halo_access", "halo_refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), desktop: true);
    }

    public async Task DisposeAsync() {
        await _host.StopAsync();
        _host.Dispose();
        _fallback.Dispose();
        Directory.Delete(_tempDir, recursive: true);
    }

    private HttpResponseMessage Respond(HttpRequestMessage request) {
        if (request.Method == HttpMethod.Post) {
            _posts.Enqueue(request.RequestUri!.AbsolutePath);
        }
        return new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StringContent("""{"id":5,"status_id":2,"summary":"Printer offline","client_name":"Client"}""", Encoding.UTF8, "application/json")
        };
    }

    private T Get<T>() where T : notnull => _host.Services.GetRequiredService<T>();

    private static ApiPolicy Policy(string? name, string? value) =>
        new(ApiPolicyOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
            name is null ? [] : new Dictionary<string, string?> { [name] = value }).Build()));

    private Task<string> AddActionAsync(
        string note = "Fixed", bool sendEmail = false, string? emailTo = null, bool confirm = false, string? token = null,
        McpServer? server = null, ApiPolicy? policy = null) =>
        HaloPsaMcpTools.HalopsaAddAction(
            _config, _host.MessageBus(), Get<AttachmentOptions>(), Get<HaloPsaClientFactory>(), null, policy ?? Policy(null, null),
            Get<ApiConfirmationTokens>(), Get<ApiCatalogService>(), Get<ApiCatalogOverlay>(), ticket_id: 5, outcome_id: 3, note: note,
            send_email: sendEmail, email_to: emailTo, confirm: confirm, confirmation_token: token, server: server);

    private Task<string> CreateTicketAsync(bool sendEmail, bool confirm = false, string? token = null) =>
        HaloPsaMcpTools.HalopsaCreateTicket(
            _config, _host.MessageBus(), Get<AttachmentOptions>(), Get<HaloPsaClientFactory>(), null, Policy(null, null),
            Get<ApiConfirmationTokens>(), summary: "Printer offline", user_id: 9, send_email: sendEmail, confirm: confirm, confirmation_token: token);

    [Fact]
    public async Task An_action_without_an_email_runs_at_once() {
        await AddActionAsync();

        Assert.Equal(["/api/Actions"], _posts);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "someone@client.example")]
    public async Task An_email_is_previewed_and_its_token_sends_exactly_that_email_once(bool sendEmail, string? emailTo) {
        var preview = JsonNode.Parse(await AddActionAsync(sendEmail: sendEmail, emailTo: emailTo))!;

        Assert.Empty(_posts);
        Assert.True(preview["dry_run"]!.GetValue<bool>());
        Assert.Equal("Printer offline", preview["target"]!["summary"]!.GetValue<string>());
        var token = preview["confirmation_token"]!.GetValue<string>();

        await Assert.ThrowsAsync<ToolInputException>(() => AddActionAsync(note: "Changed", sendEmail, emailTo, confirm: true, token));
        await Assert.ThrowsAsync<ToolInputException>(() => AddActionAsync(sendEmail: sendEmail, emailTo: "other@client.example", confirm: true, token: token));
        Assert.Empty(_posts);
        await AddActionAsync(sendEmail: sendEmail, emailTo: emailTo, confirm: true, token: token);
        await Assert.ThrowsAsync<ToolInputException>(() => AddActionAsync(sendEmail: sendEmail, emailTo: emailTo, confirm: true, token: token));
        Assert.Equal(["/api/Actions"], _posts);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_client_that_can_ask_shows_the_recipients_and_content(bool answer, int sent) {
        await using var user = await ElicitingMcpClient.StartAsync(answer);
        var recipients = string.Join(';', Enumerable.Range(0, 40).Select(i => $"person{i}@client.example"));

        await user.RunAsync((server, _) => AddActionAsync(note: "Please read", emailTo: recipients, confirm: true, server: server));

        var prompt = Assert.Single(user.Prompts);
        Assert.Contains("person39@client.example", prompt, StringComparison.Ordinal);
        Assert.Contains("Please read", prompt, StringComparison.Ordinal);
        Assert.Contains("Printer offline", prompt, StringComparison.Ordinal);
        Assert.Equal(sent, _posts.Count);
    }

    [Fact]
    public async Task Requiring_a_person_refuses_the_email_when_nobody_can_be_asked() {
        var result = await AddActionAsync(sendEmail: true, confirm: true, policy: Policy(ApiPolicyOptions.RequireHumanConfirmationEnv, "true"));

        Assert.DoesNotContain("confirmation_token", result, StringComparison.Ordinal);
        Assert.Empty(_posts);
    }

    [Fact]
    public async Task Allowing_side_effects_sends_without_asking() {
        await AddActionAsync(sendEmail: true, policy: Policy(ApiPolicyOptions.MaxTierEnv, "side-effect"));

        Assert.Equal(["/api/Actions"], _posts);
    }

    [Fact]
    public async Task A_new_ticket_asks_only_when_it_would_email() {
        var preview = JsonNode.Parse(await CreateTicketAsync(sendEmail: true))!;
        Assert.Empty(_posts);

        await CreateTicketAsync(sendEmail: true, confirm: true, token: preview["confirmation_token"]!.GetValue<string>());
        await CreateTicketAsync(sendEmail: false);

        Assert.Equal(["/api/Tickets", "/api/Tickets"], _posts);
    }
}
