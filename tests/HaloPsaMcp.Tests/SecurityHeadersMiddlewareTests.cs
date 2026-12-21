using HaloPsaMcp.Modules.Common.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HaloPsaMcp.Tests;

public class SecurityHeadersMiddlewareTests {
    private static async Task<IHeaderDictionary> HeadersForAsync(string path) {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        await new SecurityHeadersMiddleware(_ => Task.CompletedTask).InvokeAsync(context);
        return context.Response.Headers;
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/success")]
    [InlineData("/authorize")]
    [InlineData("/callback")]
    [InlineData("/token")]
    [InlineData("/register")]
    [InlineData("/mcp")]
    [InlineData("/health")]
    [InlineData("/")]
    public async Task Every_response_forbids_framing_sniffing_and_referrers(string path) {
        var headers = await HeadersForAsync(path);

        Assert.Equal("nosniff", headers.XContentTypeOptions.ToString());
        Assert.Equal("DENY", headers.XFrameOptions.ToString());
        Assert.Equal("frame-ancestors 'none'", headers.ContentSecurityPolicy.ToString());
        Assert.Equal("no-referrer", headers["Referrer-Policy"].ToString());
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/success")]
    [InlineData("/authorize")]
    [InlineData("/callback")]
    [InlineData("/token")]
    [InlineData("/register")]
    [InlineData("/TOKEN")]
    public async Task Sign_in_and_oauth_responses_are_not_cached(string path) {
        var headers = await HeadersForAsync(path);

        Assert.Equal("no-store", headers.CacheControl.ToString());
        Assert.Equal("no-cache", headers.Pragma.ToString());
    }

    [Theory]
    [InlineData("/mcp")]
    [InlineData("/health")]
    [InlineData("/")]
    [InlineData("/.well-known/oauth-authorization-server")]
    [InlineData("/tokens")]
    public async Task Other_responses_keep_their_own_caching(string path) {
        var headers = await HeadersForAsync(path);

        Assert.False(headers.ContainsKey("Cache-Control"));
        Assert.False(headers.ContainsKey("Pragma"));
    }
}
