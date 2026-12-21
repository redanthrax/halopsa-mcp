using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Workflow;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class WorkflowOptionsTests : IDisposable {
    private readonly Dictionary<string, string?> _priorEnv = [];
    private readonly McpHostMode _priorMode = McpRuntime.HostMode;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-workflow-" + Guid.NewGuid().ToString("N"));

    private const string ValidRules = """
        {
          "rules": [
            {
              "name": "triage-new-tickets",
              "events": ["New Ticket Logged", 1032],
              "conditions": { "ticket_type_ids": [1], "teams": ["Service Desk"] },
              "prompt": "Suggest a category, priority and team.",
              "model": "claude-haiku-5-5",
              "allowed_tools": ["get_ticket", "list_lookups", "propose_changes"],
              "max_tokens": 50000,
              "timeout_seconds": 60
            }
          ]
        }
        """;

    public WorkflowOptionsTests() => Directory.CreateDirectory(_dir);

    private void SetEnv(string name, string? value) {
        _priorEnv.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    private string RulesFile(string json) {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        return path;
    }

    private static WorkflowOptions Load(Dictionary<string, string?>? values = null) =>
        WorkflowOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values ?? []).Build());

    private Dictionary<string, string?> Configure(string rules) {
        SetEnv(WorkflowOptions.EnabledEnv, "true");
        SetEnv(WorkflowOptions.ApiKeyEnv, "sk-test");
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, null);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv + "_FILE", null);
        SetEnv(WorkflowOptions.OpenAiApiKeyEnv, null);
        SetEnv(WorkflowOptions.AzureOpenAiApiKeyEnv, null);
        SetEnv(WorkflowOptions.GitHubTokenEnv, null);
        SetEnv(WorkflowOptions.GeminiApiKeyEnv, null);
        SetEnv(WorkflowOptions.ClientSecretEnv, "secret");
        SetEnv("HALOPSA_WEBHOOK_SECRET", "hook");
        McpRuntime.HostMode = McpHostMode.Http;
        return new Dictionary<string, string?> {
            [WorkflowOptions.ClientIdEnv] = "workflow-app",
            [WorkflowOptions.RulesFileEnv] = RulesFile(rules),
            [WorkflowOptions.NoteOutcomeEnv] = "7"
        };
    }

    [Fact]
    public void Worker_is_off_without_the_opt_in() {
        SetEnv(WorkflowOptions.EnabledEnv, null);
        SetEnv(WorkflowOptions.ApiKeyEnv, null);
        SetEnv(WorkflowOptions.ApiKeyEnv + "_FILE", null);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, null);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv + "_FILE", null);
        McpRuntime.HostMode = McpHostMode.Http;

        var options = Load(new Dictionary<string, string?> { [WorkflowOptions.ClientIdEnv] = "ignored" });

        Assert.False(options.Enabled);
        Assert.False(WorkflowOptions.WorkerConfigured);
        Assert.False(WorkflowOptions.ApiKeyWithoutOptIn);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void A_stray_api_key_leaves_the_worker_off(string? enabled) {
        SetEnv(WorkflowOptions.EnabledEnv, enabled);
        SetEnv(WorkflowOptions.ApiKeyEnv, "sk-test");
        SetEnv(WorkflowOptions.ClientSecretEnv, null);
        McpRuntime.HostMode = McpHostMode.Http;

        Assert.False(Load().Enabled);
        Assert.False(WorkflowOptions.WorkerConfigured);
        Assert.True(WorkflowOptions.ApiKeyWithoutOptIn);
    }

    [Fact]
    public void Opting_in_without_a_key_fails_startup() {
        SetEnv(WorkflowOptions.EnabledEnv, "TRUE");
        SetEnv(WorkflowOptions.ApiKeyEnv, null);
        SetEnv(WorkflowOptions.ApiKeyEnv + "_FILE", null);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, null);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv + "_FILE", null);
        McpRuntime.HostMode = McpHostMode.Http;

        var ex = Assert.Throws<InvalidOperationException>(() => Load());

        Assert.Contains(WorkflowOptions.ApiKeyEnv, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_is_off_in_desktop_stdio_mode_even_with_a_key() {
        SetEnv(WorkflowOptions.EnabledEnv, "true");
        SetEnv(WorkflowOptions.ApiKeyEnv, "sk-test");
        McpRuntime.HostMode = McpHostMode.DesktopStdio;

        Assert.False(Load().Enabled);
    }

    [Fact]
    public void A_key_without_the_rest_fails_startup_listing_every_missing_setting() {
        SetEnv(WorkflowOptions.EnabledEnv, "true");
        SetEnv(WorkflowOptions.ApiKeyEnv, "sk-test");
        SetEnv(WorkflowOptions.ClientSecretEnv, null);
        SetEnv("HALOPSA_WEBHOOK_SECRET", null);
        McpRuntime.HostMode = McpHostMode.Http;

        var ex = Assert.Throws<InvalidOperationException>(() => Load());

        Assert.Contains(WorkflowOptions.ClientIdEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains(WorkflowOptions.ClientSecretEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains(WorkflowOptions.RulesFileEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains(WorkflowOptions.NoteOutcomeEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains("HALOPSA_WEBHOOK_SECRET", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-test", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Valid_configuration_loads_rules_and_defaults() {
        var options = Load(Configure(ValidRules));

        Assert.True(options.Enabled);
        Assert.Equal(WorkflowOptions.DefaultModel, options.Model);
        Assert.Equal(TimeSpan.FromHours(72), options.ProposalTtl);
        Assert.Equal(100, options.MaxRunsPerDay);
        var rule = Assert.Single(options.Rules);
        Assert.Equal([3, 1032], rule.Events.Order());
        Assert.Equal("claude-haiku-5-5", rule.Model);
        Assert.Equal(50_000, rule.MaxTokens);
        Assert.Equal(nameof(WorkflowOptions), options.ToString());
    }

    [Fact]
    public void OpenAi_provider_uses_openai_defaults_and_fallback_key() {
        var values = Configure(ValidRules);
        SetEnv(WorkflowOptions.ApiKeyEnv, null);
        SetEnv(WorkflowOptions.OpenAiApiKeyEnv, "sk-openai-test");
        values[WorkflowOptions.ProviderEnv] = WorkflowOptions.OpenAiProvider;

        var options = Load(values);

        Assert.Equal(WorkflowOptions.OpenAiProvider, options.Provider);
        Assert.Equal("sk-openai-test", options.ApiKey);
        Assert.Equal(WorkflowOptions.DefaultOpenAiModel, options.Model);
        Assert.Equal(WorkflowOptions.NoEffort, options.Effort);
        Assert.Equal("https://api.openai.com/v1", options.BaseUrl);
    }

    [Fact]
    public void Generic_workflow_api_key_overrides_provider_specific_key() {
        var values = Configure(ValidRules);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, "generic-key");
        SetEnv(WorkflowOptions.GitHubTokenEnv, "ghp-fallback");
        values[WorkflowOptions.ProviderEnv] = WorkflowOptions.GitHubModelsProvider;

        var options = Load(values);

        Assert.Equal("generic-key", options.ApiKey);
        Assert.Equal(WorkflowOptions.DefaultGitHubModel, options.Model);
        Assert.Equal("https://models.github.ai/inference", options.BaseUrl);
    }

    [Fact]
    public void Azure_and_openai_compatible_require_base_url_and_model() {
        var values = Configure(ValidRules);
        SetEnv(WorkflowOptions.ApiKeyEnv, null);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, "compat-key");
        values[WorkflowOptions.ProviderEnv] = WorkflowOptions.AzureOpenAiProvider;

        var ex = Assert.Throws<InvalidOperationException>(() => Load(values));

        Assert.Contains(WorkflowOptions.BaseUrlEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains(WorkflowOptions.ModelEnv, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://example.com/v1")]
    [InlineData("https://user:pass@example.com/v1")]
    [InlineData("https://example.com/v1?foo=bar")]
    [InlineData("not-a-url")]
    public void Invalid_base_urls_fail_startup(string rawEndpoint) {
        var values = Configure(ValidRules);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, "compat-key");
        values[WorkflowOptions.ProviderEnv] = WorkflowOptions.OpenAiCompatibleProvider;
        values[WorkflowOptions.BaseUrlEnv] = rawEndpoint;
        values[WorkflowOptions.ModelEnv] = "llama3.3:70b";

        var ex = Assert.Throws<InvalidOperationException>(() => Load(values));

        Assert.Contains(WorkflowOptions.BaseUrlEnv, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Localhost_http_base_url_and_namespaced_model_are_accepted() {
        var values = Configure(ValidRules);
        SetEnv(WorkflowOptions.WorkflowApiKeyEnv, "ollama");
        values[WorkflowOptions.ProviderEnv] = WorkflowOptions.OpenAiCompatibleProvider;
        values[WorkflowOptions.BaseUrlEnv] = "http://localhost:11434/v1/";
        values[WorkflowOptions.ModelEnv] = "llama3.3:70b";

        var options = Load(values);

        Assert.Equal("http://localhost:11434/v1", options.BaseUrl);
        Assert.Equal("llama3.3:70b", options.Model);
    }

    [Fact]
    public void Unknown_provider_fails_startup() {
        var values = Configure(ValidRules);
        values[WorkflowOptions.ProviderEnv] = "mystery-llm";

        var ex = Assert.Throws<InvalidOperationException>(() => Load(values));

        Assert.Contains(WorkflowOptions.ProviderEnv, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("claude-haiku-5-5", true)]
    [InlineData("gpt-5-mini", true)]
    [InlineData("openai/gpt-4.1", true)]
    [InlineData("llama3.3:70b", true)]
    [InlineData("Not A Model", false)]
    [InlineData("foo/../bar", false)]
    [InlineData("a//b", false)]
    public void Model_names_are_validated(string model, bool expected) =>
        Assert.Equal(expected, WorkflowOptions.IsModelName(model));

    [Fact]
    public void Limits_and_approvers_are_validated() {
        var values = Configure(ValidRules);
        values[WorkflowOptions.MaxRunsPerDayEnv] = "0";
        values[WorkflowOptions.ApproversEnv] = "12, team:desk";
        values[WorkflowOptions.ModelEnv] = "Not A Model";

        var ex = Assert.Throws<InvalidOperationException>(() => Load(values));

        Assert.Contains(WorkflowOptions.MaxRunsPerDayEnv, ex.Message, StringComparison.Ordinal);
        Assert.Contains("'team:desk' isn't an agent id", ex.Message, StringComparison.Ordinal);
        Assert.Contains(WorkflowOptions.ModelEnv, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Approval_applications_default_to_the_agent_web_app_and_can_be_listed() {
        var defaults = Load(Configure(ValidRules));
        var values = Configure(ValidRules);
        values[WorkflowOptions.ApprovalApplicationsEnv] = " Example Mobile App , nethelpdesk-agent-web-application ";
        var listed = Load(values);

        Assert.Equal([WorkflowOptions.AgentWebApplication], defaults.ApprovalApplications);
        Assert.True(listed.ApprovalApplications.SetEquals(["example mobile app", WorkflowOptions.AgentWebApplication]));
    }

    [Fact]
    public void Invalid_rules_fail_startup_with_each_problem() {
        var ex = Assert.Throws<InvalidOperationException>(() => Load(Configure("""
            {
              "rules": [
                { "name": "Bad Name", "events": ["Client Created"], "prompt": "", "allowed_tools": ["api_invoke"], "colour": "red" },
                { "name": "ok", "events": [3], "prompt": "p", "allowed_tools": ["get_ticket"], "conditions": { "agent_ids": [1] } },
                { "name": "ok", "events": [3], "prompt": "p", "allowed_tools": ["propose_changes"], "max_tokens": 5 }
              ]
            }
            """)));

        Assert.Contains("name 'Bad Name'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("isn't a ticket event", ex.Message, StringComparison.Ordinal);
        Assert.Contains("prompt must be a non-empty string", ex.Message, StringComparison.Ordinal);
        Assert.Contains("'api_invoke' isn't a workflow tool", ex.Message, StringComparison.Ordinal);
        Assert.Contains("unknown field 'colour'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("must include propose_changes", ex.Message, StringComparison.Ordinal);
        Assert.Contains("unknown condition 'agent_ids'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("max_tokens must be an integer", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[]", "\"rules\" array")]
    [InlineData("""{"rules": []}""", "\"rules\" is empty")]
    [InlineData("""{"rules": [{"name":"a","events":[3],"prompt":"p","allowed_tools":["propose_changes"]},{"name":"a","events":[3],"prompt":"p","allowed_tools":["propose_changes"]}]}""", "used more than once")]
    public void Rule_file_shape_errors_are_reported(string json, string expected) {
        var (_, errors) = WorkflowRules.Parse(json);

        Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void The_shipped_example_rules_file_is_valid() {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "workflow-rules.example.json");
        var (rules, errors) = WorkflowRules.Parse(File.ReadAllText(path));

        Assert.Empty(errors);
        Assert.NotEmpty(rules);
    }

    [Fact]
    public void Workflow_toolset_joins_the_defaults_only_when_the_worker_runs() {
        var empty = new ConfigurationBuilder().Build();

        Assert.False(McpToolsets.FromConfiguration(empty).IsAllowed("halopsa_workflow_proposals_list"));
        Assert.True(McpToolsets.FromConfiguration(empty, workflow: true).IsAllowed("halopsa_workflow_proposal_approve"));
        Assert.True(McpToolsets.FromConfiguration(empty, webhookReceiver: true, workflow: true).IsAllowed("halopsa_events_list"));
        Assert.True(McpToolsets.IsWrite("halopsa_workflow_proposal_approve"));
        Assert.False(McpToolsets.IsWrite("halopsa_workflow_proposal_reject"));
        var explicitList = McpToolsets.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { [McpToolsets.ToolsetsEnv] = "core" }).Build(), workflow: true);
        Assert.False(explicitList.IsAllowed("halopsa_workflow_proposals_list"));
    }

    public void Dispose() {
        foreach (var (name, value) in _priorEnv) {
            Environment.SetEnvironmentVariable(name, value);
        }
        McpRuntime.HostMode = _priorMode;
        Directory.Delete(_dir, recursive: true);
    }
}
