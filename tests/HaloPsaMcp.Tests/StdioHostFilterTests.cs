using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class StdioHostFilterTests {
    private static AppConfig Config(string authBaseUrl, string publicBaseUrl = "") =>
        new() { AuthBaseUrl = authBaseUrl, PublicBaseUrl = publicBaseUrl };

    [Theory]
    [InlineData("localhost:3000")]
    [InlineData("LOCALHOST:3000")]
    [InlineData("127.0.0.1:3000")]
    [InlineData("[::1]:3000")]
    [InlineData("localhost:49152")]
    [InlineData("127.0.0.1")]
    public async Task Loopback_hosts_reach_the_listener_on_any_port(string host) {
        var (status, called) = await SendAsync(host, Config("http://localhost:3000"));

        Assert.True(called);
        Assert.Equal(StatusCodes.Status200OK, status);
    }

    [Theory]
    [InlineData("attacker.example:3000")]
    [InlineData("attacker.example")]
    [InlineData("localhost.attacker.example:3000")]
    [InlineData("10.0.0.5:3000")]
    public async Task Other_hosts_get_misdirected_request(string host) {
        var (status, called) = await SendAsync(host, Config("http://localhost:3000"));

        Assert.False(called);
        Assert.Equal(StatusCodes.Status421MisdirectedRequest, status);
    }

    [Theory]
    [InlineData("mcp.internal.test:3000")]
    [InlineData("mcp.internal.test:8443")]
    [InlineData("MCP.internal.test")]
    public async Task The_auth_base_url_host_is_accepted_on_any_port(string host) {
        var (status, called) = await SendAsync(host, Config("http://mcp.internal.test:3000"));

        Assert.True(called);
        Assert.Equal(StatusCodes.Status200OK, status);
    }

    [Fact]
    public void The_public_base_url_host_is_accepted() {
        var config = Config("http://localhost:3000", "http://status.internal.test:3000");

        Assert.True(StdioHostFilter.IsAllowed("status.internal.test", config));
        Assert.False(StdioHostFilter.IsAllowed("attacker.example", config));
    }

    [Fact]
    public void A_raw_ipv6_loopback_host_is_accepted() =>
        Assert.True(StdioHostFilter.IsAllowed("::1", Config("http://localhost:3000")));

    private static async Task<(int Status, bool Called)> SendAsync(string host, AppConfig config) {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString(host);
        var called = false;

        await StdioHostFilter.InvokeAsync(context, _ => {
            called = true;
            return Task.CompletedTask;
        }, config);

        return (context.Response.StatusCode, called);
    }
}
