using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class ApprovalCommandGuardTests {
    private const string Create = """{"ticket_id":24,"outcome_id":7,"hiddenfromuser":true,"note":"approve WF-ABC234"}""";
    private const string Edit = """{"id":56,"ticket_id":24,"note_html":"<p>Checked.</p><p>reject WF-ABC234 wrong team</p>"}""";
    private const string EditNote = """{"id":56,"ticket_id":24,"note":"approve WF-ABC234"}""";
    private static readonly AppConfig Config = new() { AuthBaseUrl = "http://localhost:3000" };

    private static Task<string> InvokeAsync(RawApiHarness h, McpServer? server, string body, string endpoint = "/api/Actions") =>
        HaloPsaMcpTools.HalopsaApiInvoke(h.Api, h.Fixture.Factory, null, Config, endpoint, "POST", JsonElement.Parse(body), null, null, server,
            CancellationToken.None);

    [Theory]
    [InlineData(Create)]
    [InlineData(Edit)]
    [InlineData(EditNote)]
    [InlineData("[" + Create + "]")]
    public async Task Raw_api_writes_that_create_or_edit_a_note_with_a_workflow_command_are_refused(string body) {
        await using var h = await RawApiHarness.CreateAsync();

        var ex = await Assert.ThrowsAsync<ToolInputException>(() => InvokeAsync(h, null, body));

        Assert.Equal(ApprovalCommandGuard.Refusal, ex.Message);
        Assert.Equal(0, h.Halo.Count("POST", "/api/Actions"));
    }

    [Fact]
    public async Task Normal_notes_and_other_endpoints_are_not_affected() {
        await using var h = await RawApiHarness.CreateAsync();

        var note = JsonElement.Parse(await InvokeAsync(h, null, """{"id":56,"ticket_id":24,"note":"Called the user back."}"""));
        var ticket = JsonElement.Parse(await InvokeAsync(h, null, """{"id":12,"summary":"approve WF-ABC234"}""", "/api/Tickets"));

        Assert.True(note.GetProperty("executed").GetBoolean());
        Assert.True(ticket.GetProperty("executed").GetBoolean());
    }

    [Fact]
    public async Task A_command_runs_only_when_the_user_confirms_it() {
        await using var h = await RawApiHarness.CreateAsync();
        await using var user = await ElicitingMcpClient.StartAsync(false, true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => user.RunAsync((server, _) => InvokeAsync(h, server, EditNote)));
        Assert.Equal(0, h.Halo.Count("POST", "/api/Actions"));
        var saved = JsonElement.Parse(await user.RunAsync((server, _) => InvokeAsync(h, server, EditNote)));

        Assert.True(saved.GetProperty("executed").GetBoolean());
        Assert.Equal(1, h.Halo.Count("POST", "/api/Actions"));
        Assert.Contains("workflow command", user.Prompts.First(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_action_refuses_a_command_in_the_note_or_in_fields() {
        var inNote = await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaAddAction(
            Config, null!, null!, null!, null!, null!, ticket_id: 24, outcome_id: 7, note: "approve WF-ABC234"));
        using var fields = JsonDocument.Parse("""{"note_html":"<div>reject WF-ABC234</div>"}""");
        var inFields = await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaAddAction(
            Config, null!, null!, null!, null!, null!, ticket_id: 24, outcome_id: 7, note: "Checked.", fields: fields.RootElement));

        Assert.Equal(ApprovalCommandGuard.Refusal, inNote.Message);
        Assert.Equal(ApprovalCommandGuard.Refusal, inFields.Message);
    }
}
