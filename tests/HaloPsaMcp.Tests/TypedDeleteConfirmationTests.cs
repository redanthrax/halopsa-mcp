using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class TypedDeleteConfirmationTests : IAsyncLifetime {
    private static readonly AppConfig AppCfg = new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HaloPsa = new HaloPsaSettings { Url = "https://test.halopsa.com", ClientId = "test-client" }
    };

    private readonly ApiConfirmationTokens _tokens = new(
        DataProtectionProvider.Create("HaloPsaMcp.Tests.Deletes"), new MemoryApiConfirmationReplayStore(TimeProvider.System), TimeProvider.System);
    private readonly List<string> _deletes = [];
    private HaloPsaTestHelpers.Fixture _fixture = null!;

    public async Task InitializeAsync() => _fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(new StubHttpHandler {
        Responder = req => {
            if (req.Method == HttpMethod.Delete) {
                _deletes.Add(req.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("""{"id":55,"subject":"Onsite visit","internal_blob":"hidden"}""", Encoding.UTF8, "application/json")
            };
        }
    });

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private Task<string> DeleteAsync(int id = 55, bool confirm = false, string? token = null, McpServer? server = null, bool requireHuman = false) =>
        HaloPsaMcpTools.HalopsaDeleteAppointment(_fixture.Factory, null, AppCfg, Policy(requireHuman), _tokens, id, confirm, token, server);

    private static ApiPolicy Policy(bool requireHuman) =>
        new(ApiPolicyOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [ApiPolicyOptions.RequireHumanConfirmationEnv] = requireHuman ? "true" : null
        }).Build()));

    [Fact]
    public async Task Without_prompts_the_first_call_previews_and_the_token_deletes_once() {
        var preview = JsonNode.Parse(await DeleteAsync())!;

        Assert.Empty(_deletes);
        Assert.Equal("Onsite visit", preview["target"]!["subject"]!.GetValue<string>());
        Assert.False(preview["target"]!.AsObject().ContainsKey("internal_blob"));

        var token = preview["confirmation_token"]!.GetValue<string>();
        await Assert.ThrowsAsync<ToolInputException>(() => DeleteAsync(id: 56, confirm: true, token: token));
        Assert.Contains("\"deleted_id\": 55", await DeleteAsync(confirm: true, token: token), StringComparison.Ordinal);
        await Assert.ThrowsAsync<ToolInputException>(() => DeleteAsync(confirm: true, token: token));
        Assert.Equal(["/api/Appointment/55"], _deletes);
    }

    [Fact]
    public async Task Confirm_without_a_token_only_previews() {
        Assert.Contains("confirmation_token", await DeleteAsync(confirm: true), StringComparison.Ordinal);
        Assert.Empty(_deletes);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_client_that_can_ask_leaves_the_decision_to_the_user(bool answer, int deletes) {
        await using var user = await ElicitingMcpClient.StartAsync(answer);

        var result = await user.RunAsync((server, _) => DeleteAsync(server: server));

        Assert.Contains("Onsite visit", Assert.Single(user.Prompts), StringComparison.Ordinal);
        Assert.DoesNotContain("confirmation_token", result, StringComparison.Ordinal);
        Assert.Equal(deletes, _deletes.Count);
    }

    [Fact]
    public async Task Requiring_a_person_withholds_the_token() {
        Assert.DoesNotContain("confirmation_token", await DeleteAsync(requireHuman: true), StringComparison.Ordinal);
        Assert.Empty(_deletes);
    }
}
