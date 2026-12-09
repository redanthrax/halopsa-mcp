using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Users;
using HaloPsaMcp.Modules.HaloPsa.Queries.Users;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class CreateUserTests {
    private static readonly AppConfig Config = new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HaloPsa = new HaloPsaSettings { Url = "https://test.halopsa.com", ClientId = "test-client" }
    };

    private sealed class FakeUsers {
        public bool Exists { get; set; }
        public HttpStatusCode PostStatus { get; set; } = HttpStatusCode.OK;
        public bool CreateOnPost { get; set; } = true;
        public int Posts { get; private set; }
        public int Gets { get; private set; }

        public StubHttpHandler Handler => new() {
            Responder = req => {
                if (req.Method == HttpMethod.Post) {
                    Posts++;
                    Exists |= CreateOnPost;
                    return new HttpResponseMessage(PostStatus) {
                        Content = new StringContent(PostStatus == HttpStatusCode.OK ? """[{"id":41}]""" : "boom", Encoding.UTF8, "application/json")
                    };
                }
                Gets++;
                var users = Exists
                    ? """{"users":[{"id":41,"name":"Ann Lee","emailaddress":"ann@example.com","client_id":7}]}"""
                    : """{"users":[]}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(users, Encoding.UTF8, "application/json") };
            }
        };
    }

    private static async Task<string> CreateAsync(FakeUsers users) {
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(users.Handler);
        return await HaloPsaMcpTools.HalopsaCreateUser(fixture.Factory, fixture.ContextAccessor, Config,
            client_id: 7, first_name: "Ann", surname: "Lee", email: "ann@example.com");
    }

    [Fact]
    public async Task A_user_created_despite_an_error_answer_is_reported_created_and_not_retried() {
        var users = new FakeUsers { PostStatus = HttpStatusCode.BadRequest };

        var result = JsonElement.Parse(await CreateAsync(users));

        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal(41, result.GetProperty("user_id").GetInt32());
        Assert.Contains("Don't retry", result.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, users.Posts);
        Assert.Equal(2, users.Gets);
    }

    [Fact]
    public async Task A_refused_create_that_left_no_user_reports_the_error_once() {
        var users = new FakeUsers { PostStatus = HttpStatusCode.BadRequest, CreateOnPost = false };

        await Assert.ThrowsAsync<HaloPsaApiException>(() => CreateAsync(users));

        Assert.Equal(1, users.Posts);
    }

    [Fact]
    public async Task An_existing_email_is_refused_without_posting() {
        var users = new FakeUsers { Exists = true };

        var ex = await Assert.ThrowsAsync<ToolInputException>(() => CreateAsync(users));

        Assert.Contains("id 41", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, users.Posts);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "agent", "/api/Agent/me")]
    [InlineData(HttpStatusCode.NotFound, "end_user", "/api/Users/me")]
    [InlineData(HttpStatusCode.Forbidden, "end_user", "/api/Users/me")]
    public async Task Get_user_without_an_id_returns_the_signed_in_agent_or_end_user(HttpStatusCode agentStatus, string identity, string lastPath) {
        var handler = new StubHttpHandler {
            Responder = req => req.RequestUri!.AbsolutePath == "/api/Agent/me"
                ? new HttpResponseMessage(agentStatus) {
                    Content = new StringContent("""{"id":5,"name":"Ann Agent","email":"ann@example.com","agentphotodata":"x"}""", Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("""{"id":41,"name":"Bo User","claims":[{"type":"x"}]}""", Encoding.UTF8, "application/json")
                }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var json = JsonElement.Parse(await HaloPsaMcpTools.HalopsaGetUser(fixture.Factory, fixture.ContextAccessor, Config));

        Assert.Equal(identity, json.GetProperty("identity").GetString());
        Assert.Equal(lastPath, handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.False(json.GetProperty("data").TryGetProperty("agentphotodata", out _));
    }

    [Fact]
    public async Task Creating_a_user_evicts_cached_user_lists_but_not_other_users() {
        var users = new FakeUsers();
        using var cache = new HaloPsaReadCache(HaloPsaReadCacheTests.Options("entity,list"), NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(users.Handler, readCache: cache);

        async Task ReadAll() {
            await HaloPsaMcpTools.HalopsaGetUser(fixture.Factory, fixture.ContextAccessor, Config, 41);
            await ListUsersHandler.Handle(new ListUsersQuery(ClientId: 7), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        }

        await ReadAll();
        await ReadAll();
        var afterRead = users.Gets;
        await HaloPsaMcpTools.HalopsaCreateUser(fixture.Factory, fixture.ContextAccessor, Config, client_id: 7, name: "Bo", email: "bo@example.com");
        var afterCreate = users.Gets;
        await ReadAll();

        Assert.Equal(2, afterRead);
        Assert.Equal(afterCreate + 1, users.Gets);
    }
}
