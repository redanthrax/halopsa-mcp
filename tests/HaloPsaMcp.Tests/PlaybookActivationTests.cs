using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Patterns;
using HaloPsaMcp.Modules.Workflow;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class PlaybookActivationTests : IDisposable {
    private static readonly ApiPolicy AnyPolicy = new(new ApiPolicyOptions());
    private readonly PatternHalo _halo;
    private readonly PatternHub _hub;

    public PlaybookActivationTests() {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 14, 18, 0, 0, TimeSpan.Zero));
        var options = new PatternOptions {
            Enabled = true,
            Provider = WorkflowOptions.OpenAiProvider,
            ApiKey = "sk-test",
            Model = "gpt-5",
            ClientId = "svc",
            ClientSecret = "sec",
            NoteOutcomeId = 7,
            Kinds = [PatternOptions.DefaultSolutionKind]
        };
        _halo = new PatternHalo(new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "svc" }, options,
            new SingleHttpClientFactory(new HttpClient(new StubHttpHandler())), NullLoggerFactory.Instance, null, clock);
        _hub = new PatternHub(options, new MemoryPatternStore(clock), _halo, null, null);
    }

    public void Dispose() => _halo.Dispose();

    private Task<string> UpsertAsync(
        McpServer? server, string? status = null, string? actionMode = null, string? id = null, string guidance = "Check the sender, then release.",
        ApiPolicy? policy = null, string? triggerName = null) =>
        HaloPsaMcpTools.HalopsaPlaybookUpsert(_hub, null, kind: "procedure", title: "Quarantine release review",
            problem_summary: "A user asks to release a quarantined message.", guidance: guidance, id: id, team: "Service Desk",
            action_mode: actionMode, trigger_name: triggerName, status: status, policy: policy ?? AnyPolicy, server: server);

    private async Task<int> CountAsync() =>
        JsonElement.Parse(await HaloPsaMcpTools.HalopsaPlaybooksList(_hub)).GetProperty("count").GetInt32();

    [Fact]
    public async Task Turning_on_a_playbook_asks_the_user_and_saves_only_on_confirm() {
        await using var user = await ElicitingMcpClient.StartAsync(false, true);

        var declined = JsonElement.Parse(await user.RunAsync((server, _) => UpsertAsync(server, status: "pinned", actionMode: "proposal")));
        Assert.Equal(0, await CountAsync());
        var saved = JsonElement.Parse(await user.RunAsync((server, _) => UpsertAsync(server, status: "pinned", actionMode: "proposal")));

        Assert.False(declined.GetProperty("saved").GetBoolean());
        Assert.Contains("declined", declined.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.True(saved.GetProperty("saved").GetBoolean());
        Assert.Equal(1, await CountAsync());
        var prompt = user.Prompts.First();
        Assert.Contains("Quarantine release review", prompt, StringComparison.Ordinal);
        Assert.Contains("procedure", prompt, StringComparison.Ordinal);
        Assert.Contains("proposal", prompt, StringComparison.Ordinal);
        Assert.Contains("pinned", prompt, StringComparison.Ordinal);
        Assert.Contains("team Service Desk", prompt, StringComparison.Ordinal);
        Assert.Contains("Check the sender", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("disabled", "private_note")]
    [InlineData("active", "suggest_only")]
    public async Task Playbooks_that_automate_nothing_save_without_asking(string status, string actionMode) {
        await using var user = await ElicitingMcpClient.StartAsync();

        var saved = JsonElement.Parse(await user.RunAsync((server, _) => UpsertAsync(server, status: status, actionMode: actionMode)));

        Assert.True(saved.GetProperty("saved").GetBoolean());
        Assert.Empty(user.Prompts);
    }

    [Fact]
    public async Task Editing_an_active_playbook_asks_again_only_when_its_automation_changes() {
        await using var user = await ElicitingMcpClient.StartAsync(true, false);
        var id = JsonElement.Parse(await user.RunAsync((server, _) => UpsertAsync(server, status: "active")))
            .GetProperty("playbook").GetProperty("id").GetString();

        var edited = JsonElement.Parse(await user.RunAsync((server, _) => UpsertAsync(server, id: id, guidance: "Check the sender and the links.")));
        var toTrigger = JsonElement.Parse(await user.RunAsync((server, _) =>
            UpsertAsync(server, id: id, actionMode: "trigger", triggerName: "quarantine-review")));

        Assert.True(edited.GetProperty("saved").GetBoolean());
        Assert.False(toTrigger.GetProperty("saved").GetBoolean());
        Assert.Equal(2, user.Prompts.Count);
        Assert.Contains("quarantine-review", user.Prompts.Last(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Required_human_confirmation_refuses_activation_when_the_client_cannot_ask() {
        var policy = new ApiPolicy(new ApiPolicyOptions { RequireHumanConfirmation = true });

        var refused = JsonElement.Parse(await UpsertAsync(null, status: "active", policy: policy));
        var draft = JsonElement.Parse(await UpsertAsync(null, status: "disabled", policy: policy));

        Assert.False(refused.GetProperty("saved").GetBoolean());
        Assert.Contains("requires a person to confirm", refused.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.True(draft.GetProperty("saved").GetBoolean());
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Without_elicitation_activation_saves_as_before() {
        var saved = JsonElement.Parse(await UpsertAsync(null, status: "pinned"));

        Assert.True(saved.GetProperty("saved").GetBoolean());
    }
}
