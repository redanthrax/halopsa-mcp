using HaloPsaMcp.Modules.Common.Security;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class HttpStartupGuardsTests {
    private static readonly string[] Vars = [
        "MCP_DCR_INITIAL_ACCESS_TOKEN", "MCP_ALLOW_OPEN_DCR", "MCP_DCR_ALLOWED_REDIRECT_URIS", "MCP_DCR_ALLOW_ANY_REDIRECT"
    ];

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData(null, "1", null, null)]
    [InlineData("secret", "1", null, null)]
    [InlineData(null, "1", "not a uri", null)]
    public void Refuses_open_registration_without_an_allowlist(string? iat, string? open, string? allowlist, string? allowAny) {
        WithEnv(iat, open, allowlist, allowAny, () => {
            var ex = Assert.Throws<InvalidOperationException>(HttpStartupGuards.EnsureHttpModeSecurity);
            Assert.Contains("MCP_DCR_ALLOWED_REDIRECT_URIS", ex.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("secret", null, null, null)]
    [InlineData(null, "1", "https://claude.ai/api/mcp/auth_callback", null)]
    [InlineData(null, null, "https://claude.ai/api/mcp/auth_callback", null)]
    [InlineData(null, "1", null, "1")]
    public void Starts_when_registration_is_gated_or_restricted(string? iat, string? open, string? allowlist, string? allowAny) {
        WithEnv(iat, open, allowlist, allowAny, HttpStartupGuards.EnsureHttpModeSecurity);
    }

    [Theory]
    [InlineData("HALOPSA_URL", "http://tenant.halopsa.example")]
    [InlineData("AUTH_BASE_URL", "http://mcp.example.com:3000")]
    [InlineData("HALOPSA_PUBLIC_URL", "http://10.0.0.5")]
    public void Refuses_cleartext_urls_to_other_hosts(string setting, string address) {
        WithAllowHttpUrls(null, () => {
            var ex = Assert.Throws<InvalidOperationException>(() =>
                HttpStartupGuards.EnsureUrlsUseTls(("HALOPSA_URL", "https://tenant.halopsa.example"), (setting, address)));
            Assert.Contains(setting, ex.Message, StringComparison.Ordinal);
            Assert.Contains(HttpStartupGuards.AllowHttpUrlsEnv, ex.Message, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("https://mcp.example.com")]
    [InlineData("http://localhost:3000")]
    [InlineData("http://127.0.0.1:3000")]
    [InlineData("http://[::1]:3000")]
    [InlineData("")]
    [InlineData(null)]
    public void Accepts_https_and_loopback_urls(string? address) {
        WithAllowHttpUrls(null, () => HttpStartupGuards.EnsureUrlsUseTls(("AUTH_BASE_URL", address)));
    }

    [Fact]
    public void Opt_out_accepts_cleartext_urls_to_other_hosts() {
        WithAllowHttpUrls("1", () => HttpStartupGuards.EnsureUrlsUseTls(("HALOPSA_URL", "http://tenant.halopsa.example")));
    }

    private static void WithAllowHttpUrls(string? value, Action body) {
        Environment.SetEnvironmentVariable(HttpStartupGuards.AllowHttpUrlsEnv, value);
        try {
            body();
        } finally {
            Environment.SetEnvironmentVariable(HttpStartupGuards.AllowHttpUrlsEnv, null);
        }
    }

    private static void WithEnv(string? iat, string? open, string? allowlist, string? allowAny, Action body) {
        string?[] values = [iat, open, allowlist, allowAny];
        for (var i = 0; i < Vars.Length; i++) {
            Environment.SetEnvironmentVariable(Vars[i], values[i]);
        }
        try {
            body();
        } finally {
            foreach (var name in Vars) {
                Environment.SetEnvironmentVariable(name, null);
            }
        }
    }
}
