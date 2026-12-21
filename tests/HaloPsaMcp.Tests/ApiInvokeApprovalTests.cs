using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class ApiInvokeApprovalTests {
    private const string Void7 = "/api/Invoice/7/void";
    private const string EmailingNote = """{"id":56,"ticket_id":24,"note":"hello there","sendemail":true}""";
    private static readonly AppConfig Config = new() { AuthBaseUrl = "http://localhost:3000" };

    private static Task<string> InvokeAsync(
        RawApiHarness h, McpServer? server, string endpoint, string? body = null, bool? confirm = null, string? token = null) =>
        HaloPsaMcpTools.HalopsaApiInvoke(h.Api, h.Fixture.Factory, null, Config, endpoint, "POST",
            body is null ? null : JsonElement.Parse(body), confirm, token, server, CancellationToken.None);

    private static Task<string> AskingAsync(
        RawApiHarness h, ElicitingMcpClient user, string endpoint, string? body = null, bool? confirm = null, string? token = null) =>
        user.RunAsync((server, _) => InvokeAsync(h, server, endpoint, body, confirm, token));

    private static async Task<string> EarlierDryRunTokenAsync(RawApiHarness h, string endpoint, string? body = null) =>
        (await h.InvokeAsync(endpoint, body: body)).GetProperty("confirmation_token").GetString()!;

    [Fact]
    public async Task A_model_confirm_with_a_valid_token_still_asks_the_user() {
        await using var h = await RawApiHarness.CreateAsync();
        await using var user = await ElicitingMcpClient.StartAsync(false);
        var token = await EarlierDryRunTokenAsync(h, Void7);

        var text = await AskingAsync(h, user, Void7, confirm: true, token: token);

        Assert.Single(user.Prompts);
        Assert.Equal(0, h.Halo.Count("POST", Void7));
        Assert.DoesNotContain("confirmation_token", text, StringComparison.Ordinal);
        Assert.Contains("The user declined", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_decline_returns_no_token_and_a_later_confirm_with_an_old_token_does_not_run() {
        await using var h = await RawApiHarness.CreateAsync();
        await using var user = await ElicitingMcpClient.StartAsync(false, false);
        var oldToken = await EarlierDryRunTokenAsync(h, Void7);

        var declined = JsonElement.Parse(await AskingAsync(h, user, Void7));
        var retried = await AskingAsync(h, user, Void7, confirm: true, token: oldToken);

        Assert.True(declined.GetProperty("dry_run").GetBoolean());
        Assert.False(declined.TryGetProperty("confirmation_token", out _));
        Assert.False(declined.TryGetProperty("expires_at", out _));
        Assert.Contains("declined", declined.GetProperty("next_step").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("confirmation_token", retried, StringComparison.Ordinal);
        Assert.Equal(2, user.Prompts.Count);
        Assert.Equal(0, h.Halo.Count("POST", Void7));
    }

    [Fact]
    public async Task A_confirmation_shows_the_change_and_runs_the_write_exactly_once() {
        await using var h = await RawApiHarness.CreateAsync();
        h.Halo.Responses["GET /api/Actions/56"] = """{"id":56,"ticket_id":24,"note":"Old note"}""";
        await using var user = await ElicitingMcpClient.StartAsync(true);

        var result = JsonElement.Parse(await AskingAsync(h, user, "/api/Actions", EmailingNote));

        Assert.True(result.GetProperty("executed").GetBoolean());
        Assert.Equal(1, h.Halo.Count("POST", "/api/Actions"));
        var prompt = Assert.Single(user.Prompts);
        Assert.Contains("POST /api/Actions", prompt, StringComparison.Ordinal);
        Assert.Contains("side-effect", prompt, StringComparison.Ordinal);
        Assert.Contains("Old note", prompt, StringComparison.Ordinal);
        Assert.Contains("hello there", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancelled_prompt_runs_nothing_and_returns_no_token() {
        await using var h = await RawApiHarness.CreateAsync();
        await using var user = await ElicitingMcpClient.StartAsync();

        var text = await AskingAsync(h, user, Void7);

        Assert.Single(user.Prompts);
        Assert.DoesNotContain("confirmation_token", text, StringComparison.Ordinal);
        Assert.Equal(0, h.Halo.Count("POST", Void7));
    }

    [Fact]
    public async Task A_requested_dry_run_never_asks_and_returns_no_token() {
        await using var h = await RawApiHarness.CreateAsync();
        await using var user = await ElicitingMcpClient.StartAsync(true);

        var text = await AskingAsync(h, user, Void7, confirm: false);

        Assert.Empty(user.Prompts);
        Assert.DoesNotContain("confirmation_token", text, StringComparison.Ordinal);
        Assert.Equal(0, h.Halo.Count("POST", Void7));
    }

    [Fact]
    public async Task Plain_writes_still_run_at_once_when_the_client_can_ask() {
        await using var h = await RawApiHarness.CreateAsync();
        await using var user = await ElicitingMcpClient.StartAsync();

        var result = JsonElement.Parse(await AskingAsync(h, user, "/api/Tickets", """{"id":12,"summary":"x"}"""));

        Assert.True(result.GetProperty("executed").GetBoolean());
        Assert.Empty(user.Prompts);
    }

    [Fact]
    public async Task Required_human_confirmation_withholds_the_token_and_refuses_the_write_when_the_client_cannot_ask() {
        await using var h = await RawApiHarness.CreateAsync(RawApiHarness.Options((ApiPolicyOptions.RequireHumanConfirmationEnv, "true")));
        var token = await EarlierDryRunTokenAsync(h, Void7);

        var first = await InvokeAsync(h, null, Void7);
        var withToken = await InvokeAsync(h, null, Void7, confirm: true, token: token);
        var plain = JsonElement.Parse(await InvokeAsync(h, null, "/api/Tickets", """{"id":12,"summary":"x"}"""));

        Assert.All(new[] { first, withToken }, text => {
            Assert.DoesNotContain("confirmation_token", text, StringComparison.Ordinal);
            Assert.Contains("requires a person to confirm", text, StringComparison.Ordinal);
        });
        Assert.Equal(0, h.Halo.Count("POST", Void7));
        Assert.True(plain.GetProperty("executed").GetBoolean());
    }

    [Fact]
    public async Task Without_elicitation_the_token_flow_still_works_and_each_token_runs_once() {
        await using var h = await RawApiHarness.CreateAsync();

        var dryRun = JsonElement.Parse(await InvokeAsync(h, null, Void7));
        var token = dryRun.GetProperty("confirmation_token").GetString()!;
        var executed = JsonElement.Parse(await InvokeAsync(h, null, Void7, confirm: true, token: token));
        var replay = await Assert.ThrowsAsync<ToolInputException>(() => InvokeAsync(h, null, Void7, confirm: true, token: token));

        Assert.True(dryRun.GetProperty("dry_run").GetBoolean());
        Assert.True(executed.GetProperty("executed").GetBoolean());
        Assert.Contains("already been used", replay.Message, StringComparison.Ordinal);
        Assert.Equal(1, h.Halo.Count("POST", Void7));
    }
}
