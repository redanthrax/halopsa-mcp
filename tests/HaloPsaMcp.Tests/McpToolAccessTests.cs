using System.Net;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class McpToolAccessTests {
    private readonly ManualTimeProvider _time = new();
    private int _requests;

    private StubHttpHandler Halo(Func<HttpRequestMessage, HttpStatusCode> status) => new() {
        Responder = request => {
            Interlocked.Increment(ref _requests);
            return new HttpResponseMessage(status(request));
        }
    };

    private McpToolAccess Access(HaloPsaTestHelpers.Fixture fixture) =>
        new(fixture.Factory, fixture.TokenStore, NullLogger<McpToolAccess>.Instance, _time);

    private static async Task<HashSet<string>> ListAsync(McpToolAccess access, HttpContext? context = null) {
        var result = new ListToolsResult { Tools = [.. McpToolsets.Tools.Keys.Select(name => new Tool { Name = name })] };
        await access.ApplyAsync(result, context, CancellationToken.None);
        Assert.Equal(CacheScope.Private, result.CacheScope);
        return [.. result.Tools.Select(t => t.Name)];
    }

    [Fact]
    public async Task Refused_areas_lose_their_read_and_write_tools() {
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(Halo(r =>
            r.RequestUri!.AbsolutePath == "/api/Quotation" || r.Method == HttpMethod.Post ? HttpStatusCode.Forbidden : HttpStatusCode.OK));

        var tools = await ListAsync(Access(fixture));

        Assert.Equal(
            new[] { "/api/Quotation", McpToolAccess.SqlProbe }.SelectMany(p => McpToolAccess.ToolsByProbe[p]).Order(StringComparer.Ordinal),
            McpToolsets.Tools.Keys.Except(tools).Order(StringComparer.Ordinal));
        Assert.Contains("halopsa_run_report", tools);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task Other_errors_hide_nothing_and_temporary_ones_are_checked_again_soon(HttpStatusCode status, bool checkedAgain) {
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(Halo(_ => status));
        var access = Access(fixture);

        Assert.Equal(McpToolsets.Tools.Count, (await ListAsync(access)).Count);
        var first = _requests;
        _time.Advance(McpToolAccess.IncompleteLifetime);
        await ListAsync(access);

        Assert.Equal(checkedAgain, _requests > first);
    }

    [Fact]
    public async Task The_answer_is_kept_for_an_hour() {
        var refused = true;
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(Halo(_ => refused ? HttpStatusCode.Forbidden : HttpStatusCode.OK));
        var access = Access(fixture);
        await ListAsync(access);
        refused = false;
        var first = _requests;

        Assert.DoesNotContain("halopsa_list_items", await ListAsync(access));
        Assert.Equal(first, _requests);
        _time.Advance(McpToolAccess.Lifetime);

        Assert.Contains("halopsa_list_items", await ListAsync(access));
    }

    [Fact]
    public async Task Each_user_gets_their_own_list() {
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(Halo(r =>
            r.Headers.Authorization!.Parameter == "limited" ? HttpStatusCode.Forbidden : HttpStatusCode.OK));
        var access = Access(fixture);
        var limited = await fixture.SignInAsync("limited");
        var full = await fixture.SignInAsync("full");

        Assert.DoesNotContain("halopsa_list_tickets", await ListAsync(access, limited));
        Assert.Contains("halopsa_list_tickets", await ListAsync(access, full));
        Assert.DoesNotContain("halopsa_list_tickets", await ListAsync(access, limited));
    }

    [Fact]
    public async Task Before_sign_in_everything_is_listed_and_signing_in_asks_the_client_to_list_again() {
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(Halo(_ => HttpStatusCode.Forbidden));
        var session = await fixture.TokenStore.GetDefaultTokenAsync();
        await fixture.TokenStore.InvalidateSessionAsync(session!.SessionId);
        var access = Access(fixture);
        await using var client = await ElicitingMcpClient.StartAsync();
        Task CallAsync() => client.RunAsync(async (server, cancellationToken) => {
            await access.NotifyIfDesktopSessionChangedAsync(server, cancellationToken);
            return "";
        });

        Assert.Equal(McpToolsets.Tools.Count, (await ListAsync(access)).Count);
        Assert.Equal(0, _requests);
        await CallAsync();
        await fixture.TokenStore.CreateSessionAsync("new", "refresh", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(), desktop: true);
        await CallAsync();

        Assert.True(await client.ToolListChanges.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.DoesNotContain("halopsa_list_tickets", await ListAsync(access));
        await CallAsync();
        Assert.Equal(0, client.ToolListChanges.CurrentCount);
    }

    [Fact]
    public void Every_tool_either_follows_an_area_or_is_always_listed() {
        string[] always = ["halopsa_list_lookups", "halopsa_get_ticket_type", "halopsa_get_outcome", "halopsa_list_canned_texts",
            "halopsa_list_slas", "halopsa_get_user", "halopsa_get_schema", "halopsa_db_catalog", "halopsa_db_reference"];
        var ungated = McpToolsets.Tools.Where(t => t.Value.Toolsets.Any(s => s is McpToolsets.Core or McpToolsets.Api or McpToolsets.Events))
            .Select(t => t.Key).Concat(always);

        Assert.Equal(
            McpToolsets.Tools.Keys.Order(StringComparer.Ordinal),
            McpToolAccess.ToolsByProbe.SelectMany(p => p.Value).Concat(ungated).Order(StringComparer.Ordinal));
    }
}
