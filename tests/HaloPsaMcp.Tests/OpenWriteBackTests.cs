using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Workflow;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class OpenWriteBackTests : IDisposable {
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;

    private void SetEnv(string name, string? value) {
        _priorEnv.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose() {
        foreach (var (name, value) in _priorEnv) {
            Environment.SetEnvironmentVariable(name, value);
        }
        McpRuntime.HostMode = _priorMode;
    }

    [Fact]
    public void Standalone_proposals_config_loads_without_llm_key_or_rules_file() {
        McpRuntime.HostMode = McpHostMode.Http;
        SetEnv(WorkflowOptions.EnabledEnv, null);
        SetEnv(WorkflowOptions.ProposalsEnabledEnv, "true");
        SetEnv(WorkflowOptions.ApiKeyEnv, null);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, null);
        SetEnv(WorkflowOptions.RulesFileEnv, null);
        SetEnv(WorkflowOptions.ClientIdEnv, null);
        SetEnv(WorkflowOptions.ClientSecretEnv, null);
        SetEnv(ClientCredentialsOptions.HaloClientIdEnv, "svc-halo-id");
        SetEnv(ClientCredentialsOptions.HaloClientSecretEnv, "svc-halo-secret");

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [WorkflowOptions.ProposalsEnabledEnv] = "true",
            [ClientCredentialsOptions.HaloClientIdEnv] = "svc-halo-id",
            [WorkflowOptions.NoteOutcomeEnv] = "7"
        }).Build();

        var opts = WorkflowOptions.FromConfiguration(config);
        Assert.False(opts.Enabled);
        Assert.True(opts.ProposalsEnabled);
        Assert.Equal("svc-halo-id", opts.ClientId);
        Assert.Equal("svc-halo-secret", opts.ClientSecret);
        Assert.Equal(7, opts.NoteOutcomeId);
        Assert.Empty(opts.Rules);
    }

    [Fact]
    public async Task Workflow_proposal_create_validates_categories_and_team_and_is_idempotent_by_event_id() {
        var postedActions = new List<string>();
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/auth/token", StringComparison.Ordinal)) {
                    return JsonOk("""{"access_token":"svc-tok","expires_in":3600}""");
                }
                if (path.EndsWith("/api/Tickets/500", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    return JsonOk("""{"id":500,"summary":"Suspicious email","status_id":1}""");
                }
                if (path.EndsWith("/api/Category", StringComparison.Ordinal)) {
                    return JsonOk("""[{"id":1,"value":"Security>Phishing","category_name":"Security>Phishing"}]""");
                }
                if (path.EndsWith("/api/Team", StringComparison.Ordinal)) {
                    return JsonOk("""[{"id":1,"name":"Security","inactive":false}]""");
                }
                if (path.EndsWith("/api/Agent/me", StringComparison.Ordinal)) {
                    return JsonOk("""{"id":77,"name":"Service Bot"}""");
                }
                if (path.EndsWith("/api/Actions", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    return JsonOk("""{"actions":[]}""");
                }
                if (path.EndsWith("/api/Actions", StringComparison.Ordinal) && req.Method == HttpMethod.Post) {
                    postedActions.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                    return JsonOk("""{"id":9001}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 16, 0, 0, TimeSpan.Zero));
        var options = new WorkflowOptions {
            Enabled = false,
            ProposalsEnabled = true,
            ClientId = "svc",
            ClientSecret = "sec",
            NoteOutcomeId = 7
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "svc" };
        var factory = new SingleHttpClientFactory(new HttpClient(stub));
        using var tokenProvider = new WorkflowTokenProvider(haloConfig, options, factory, clock, NullLogger<WorkflowTokenProvider>.Instance);
        var halo = new WorkflowHalo(haloConfig, options, tokenProvider, factory, NullLoggerFactory.Instance, null);
        var store = new MemoryWorkflowStore(clock);
        var metrics = new WorkflowMetrics();
        var policy = new WorkflowPolicy(new ApiPolicy(new ApiPolicyOptions()), new ApiCatalogService());
        var proposer = new WorkflowProposer(store, halo, policy, options, metrics, clock, NullLogger<WorkflowProposer>.Instance);
        var executor = new WorkflowExecutor(store, halo, policy, options, metrics, NullLogger<WorkflowExecutor>.Instance);
        var hub = new WorkflowHub(options, store, executor, halo, proposer);

        // Invalid category is refused with suggestion
        var badEx = await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaWorkflowProposalCreate(
            hub, ticket_id: 500, rule: "quarantine-check", reasoning: "Looked suspicious",
            category_1: "NotARealCategory", team: "Security"));
        Assert.Contains("Security>Phishing", badEx.Message, StringComparison.Ordinal);

        // Valid proposal creates pending record & posts private non-emailing note
        var first = JsonElement.Parse(await HaloPsaMcpTools.HalopsaWorkflowProposalCreate(
            hub, ticket_id: 500, rule: "quarantine-check", reasoning: "SPF failed and domain newly registered.",
            category_1: "security>phishing", team: "security", private_note: "Recommend denying release.",
            source: "external-runner/1.0", event_id: "tr_abc1234567890000"));
        Assert.True(first.GetProperty("created").GetBoolean());
        var firstProp = first.GetProperty("proposal");
        Assert.Equal("Security>Phishing", firstProp.GetProperty("changes").GetProperty("category_1").GetString());
        Assert.Equal("Security", firstProp.GetProperty("changes").GetProperty("team").GetString());
        Assert.Single(postedActions);
        Assert.Contains("\"hiddenfromuser\":true", postedActions[0], StringComparison.Ordinal);
        Assert.Contains("\"sendemail\":false", postedActions[0], StringComparison.Ordinal);

        // Re-calling with same event_id returns the exact same proposal without posting a second note
        var second = JsonElement.Parse(await HaloPsaMcpTools.HalopsaWorkflowProposalCreate(
            hub, ticket_id: 500, rule: "quarantine-check", reasoning: "SPF failed and domain newly registered.",
            category_1: "Security>Phishing", team: "Security", private_note: "Recommend denying release.",
            source: "external-runner/1.0", event_id: "tr_abc1234567890000"));
        Assert.Equal(firstProp.GetProperty("id").GetString(), second.GetProperty("proposal").GetProperty("id").GetString());
        Assert.Single(postedActions);
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
