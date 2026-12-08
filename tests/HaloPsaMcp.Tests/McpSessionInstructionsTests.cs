using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Mcp;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HaloPsaMcp.Tests;

public class McpSessionInstructionsTests {
    private static AppConfig MakeConfig() => new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HttpPort = 3000,
        HaloPsa = new HaloPsaSettings {
            Url = "https://example.halopsa.com",
            ClientId = "test-client",
            TokenStorePath = "./data/tokens.json"
        }
    };

    [Fact]
    public void Build_desktop_unauthenticated_includes_login_url_and_auth_required() {
        var text = McpSessionInstructions.Build(MakeConfig(), authenticated: false, McpHostMode.DesktopStdio);

        Assert.Contains("AUTHENTICATION REQUIRED", text, StringComparison.Ordinal);
        Assert.Contains("http://localhost:3000/login", text, StringComparison.Ordinal);
        Assert.Contains("halopsa_auth_status", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_http_unauthenticated_mentions_oauth() {
        var text = McpSessionInstructions.Build(MakeConfig(), authenticated: false, McpHostMode.Http);

        Assert.Contains("OAuth", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("http://localhost:3000/login", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_authenticated_mentions_tenant_not_login_gate() {
        var text = McpSessionInstructions.Build(MakeConfig(), authenticated: true, McpHostMode.DesktopStdio);

        Assert.Contains("https://example.halopsa.com", text, StringComparison.Ordinal);
        Assert.DoesNotContain("AUTHENTICATION REQUIRED", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildForHttpSession_uses_bearer_when_present() {
        var store = new StubTokenStore(authenticated: false) {
            ValidBearer = "mcp_test_token"
        };
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer mcp_test_token";

        var text = await McpSessionInstructions.BuildForHttpSessionAsync(context, MakeConfig(), store, CancellationToken.None);

        Assert.DoesNotContain("AUTHENTICATION REQUIRED", text, StringComparison.Ordinal);
    }

    private sealed class StubTokenStore(bool authenticated) : ITokenStore {
        internal string? ValidBearer { get; init; }

        public string Backend => "stub";
        public Task<bool> HasValidTokensAsync(CancellationToken cancellationToken = default) => Task.FromResult(authenticated);
        public Task<int> GetSessionCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(authenticated ? 1 : 0);
        public Task<int> GetActiveSessionCountAsync(CancellationToken cancellationToken = default) => Task.FromResult(authenticated ? 1 : 0);

        public Task<bool> IsValidSessionAsync(string mcpToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(authenticated || (ValidBearer is not null && mcpToken == ValidBearer));

        public Task<(string AccessToken, string RefreshToken)> CreateSessionAsync(
            string haloPsaAccess, string? haloPsaRefresh, long expiresAt) =>
            throw new NotImplementedException();

        public Task<UserTokenEntry?> GetTokenAsync(string mcpToken, CancellationToken cancellationToken = default) =>
            Task.FromResult<UserTokenEntry?>(null);
        public Task<UserTokenEntry?> GetDefaultTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<UserTokenEntry?>(null);
        public Task<KeyValuePair<string, UserTokenEntry>?> GetDefaultSessionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<KeyValuePair<string, UserTokenEntry>?>(null);

        public Task UpdateSessionTokensAsync(
            string mcpToken, string newHaloAccess, string newHaloRefresh, long newExpiresAt) =>
            throw new NotImplementedException();

        public Task<KeyValuePair<string, UserTokenEntry>?> FindByRefreshTokenAsync(
            string mcpRefresh, CancellationToken cancellationToken = default) =>
            Task.FromResult<KeyValuePair<string, UserTokenEntry>?>(null);

        public Task<string> RotateRefreshTokenAsync(
            string mcpAccessToken, string newHaloAccess, string newHaloRefresh, long newExpiresAt) =>
            throw new NotImplementedException();

        public Task<bool> InvalidateSessionAsync(string mcpToken) =>
            Task.FromResult(false);

        public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
        public ValueTask<bool> CheckHealthAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(true);

        public void Dispose() { }
    }
}
