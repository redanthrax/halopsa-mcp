using HaloPsaMcp.Modules.Common.Models;
using Microsoft.AspNetCore.HttpOverrides;

namespace HaloPsaMcp.Modules.Common.Security;

internal static class TrustedProxyConfiguration {
    private static readonly string[] DefaultTrustedCidrs = ["127.0.0.0/8", "::1/128"];

    internal static void Configure(IServiceCollection services) {
        services.Configure<ForwardedHeadersOptions>(options => {
            options.ForwardedHeaders =
                ForwardedHeaders.XForwardedFor
                | ForwardedHeaders.XForwardedProto
                | ForwardedHeaders.XForwardedHost;

            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();

            var raw = AppSettings.Get("TRUSTED_PROXY_CIDRS");
            if (string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase)) {
                options.ForwardedHeaders = ForwardedHeaders.None;
                return;
            }

            var cidrs = string.IsNullOrWhiteSpace(raw) ? DefaultTrustedCidrs : raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (var cidr in cidrs) {
                options.KnownIPNetworks.Add(ParseCidr(cidr));
            }
        });
    }

    private static System.Net.IPNetwork ParseCidr(string cidr) {
        if (System.Net.IPNetwork.TryParse(cidr, out var network)) {
            return network;
        }
        if (System.Net.IPAddress.TryParse(cidr, out var address)) {
            return new System.Net.IPNetwork(address, address.GetAddressBytes().Length * 8);
        }
        throw new InvalidOperationException(
            $"TRUSTED_PROXY_CIDRS entry '{cidr}' is not an IP address or a CIDR range such as 10.42.0.0/16.");
    }
}
