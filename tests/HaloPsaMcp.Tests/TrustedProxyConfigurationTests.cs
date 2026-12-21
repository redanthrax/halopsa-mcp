using System.Net;
using HaloPsaMcp.Modules.Common.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class TrustedProxyConfigurationTests {
    private const ForwardedHeaders Forwarded = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Default_trusts_loopback_only(string? value) {
        var options = Resolve(value);

        Assert.Equal(Forwarded, options.ForwardedHeaders);
        Assert.Empty(options.KnownProxies);
        Assert.Equal(
            ["127.0.0.0/8", "::1/128"],
            options.KnownIPNetworks.Select(n => n.ToString()).Order(StringComparer.Ordinal));
        Assert.Contains(options.KnownIPNetworks, n => n.Contains(IPAddress.Loopback));
        Assert.Contains(options.KnownIPNetworks, n => n.Contains(IPAddress.IPv6Loopback));
        foreach (var address in new[] { "10.1.2.3", "172.16.0.5", "192.168.1.10", "203.0.113.7", "fd00::1" }) {
            Assert.DoesNotContain(options.KnownIPNetworks, n => n.Contains(IPAddress.Parse(address)));
        }
    }

    [Fact]
    public void Override_replaces_the_default_and_skips_invalid_entries() {
        var options = Resolve(" 10.42.0.0/16 , not-a-cidr,fd00::/8 ");

        Assert.Equal(Forwarded, options.ForwardedHeaders);
        Assert.Equal(
            ["10.42.0.0/16", "fd00::/8"],
            options.KnownIPNetworks.Select(n => n.ToString()).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(options.KnownIPNetworks, n => n.Contains(IPAddress.Loopback));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("NONE")]
    public void None_disables_forwarded_headers(string value) {
        var options = Resolve(value);

        Assert.Equal(ForwardedHeaders.None, options.ForwardedHeaders);
        Assert.Empty(options.KnownIPNetworks);
        Assert.Empty(options.KnownProxies);
    }

    private static ForwardedHeadersOptions Resolve(string? value) {
        var previous = Environment.GetEnvironmentVariable("TRUSTED_PROXY_CIDRS");
        Environment.SetEnvironmentVariable("TRUSTED_PROXY_CIDRS", value);
        try {
            var services = new ServiceCollection();
            TrustedProxyConfiguration.Configure(services);
            using var provider = services.BuildServiceProvider();
            return provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        } finally {
            Environment.SetEnvironmentVariable("TRUSTED_PROXY_CIDRS", previous);
        }
    }
}
