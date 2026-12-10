using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Mcp;
using Xunit;

namespace HaloPsaMcp.Tests;

public class SessionVersionTests {
    [Theory]
    [InlineData("2.0.0-rc.3", "2.0.0", true)]
    [InlineData("2.0.0-rc.2", "2.0.0-rc.10", true)]
    [InlineData("1.9.4", "2.0.0", true)]
    [InlineData(null, "2.0.0", true)]
    [InlineData("", "2.0.0-rc.1", true)]
    [InlineData("2.0.0", "2.0.0", false)]
    [InlineData("2.0.0+abc", "2.0.0", false)]
    [InlineData("2.0.1", "2.0.0", false)]
    [InlineData("2.0.0", "2.0.0-rc.3", false)]
    [InlineData(null, "0.0.0-dev", false)]
    [InlineData("not-a-version", "2.0.0", false)]
    [InlineData("2.0.0", "local-build", false)]
    public void Sessions_from_an_older_server_version_are_retired(string? stamp, string current, bool retired) {
        Assert.Equal(retired, SessionVersion.IsRetired(stamp, current));
    }

    [Theory]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha.beta")]
    [InlineData("1.0.0-alpha.beta", "1.0.0-beta")]
    [InlineData("1.0.0-beta.2", "1.0.0-beta.11")]
    [InlineData("1.0.0-rc.1", "1.0.0")]
    public void Prerelease_precedence_follows_semver(string lower, string higher) {
        Assert.True(SessionVersion.Compare(lower, higher) < 0);
        Assert.True(SessionVersion.Compare(higher, lower) > 0);
    }

    [Fact]
    public void New_sessions_are_stamped_with_the_running_version() {
        var entry = SessionTokens.NewSession("access", "refresh", 0, 1, out _);

        Assert.Equal(McpRuntime.Version, entry.ServerVersion);
    }

    [Fact]
    public void A_session_from_an_older_version_is_not_usable() {
        var entry = new UserTokenEntry {
            AccessToken = "access",
            RefreshToken = "refresh",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ServerVersion = "0.0.0-alpha"
        };

        Assert.False(SessionValidity.IsUsable(entry));
        Assert.True(SessionValidity.IsUsable(entry with { ServerVersion = McpRuntime.Version }));
    }
}
