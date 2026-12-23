using HaloPsaMcp.Modules.Common.Models;
using System.Globalization;

namespace HaloPsaMcp.Modules.Authentication.Services;

internal static class TokenLifetime {
    internal const string AccessTokenTtlEnv = "MCP_ACCESS_TOKEN_TTL_SECONDS";
    internal const string SessionMaxAgeEnv = "MCP_SESSION_MAX_AGE_DAYS";

    internal static TimeSpan AccessTokenTtl => TimeSpan.FromSeconds(Read(AccessTokenTtlEnv, 3600, 300, 86400));

    internal static TimeSpan SessionMaxAge => TimeSpan.FromDays(Read(SessionMaxAgeEnv, 30, 1, 365));

    private static int Read(string name, int fallback, int min, int max) {
        var raw = AppSettings.Get(name);
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) {
            return fallback;
        }
        return Math.Clamp(value, min, max);
    }
}
