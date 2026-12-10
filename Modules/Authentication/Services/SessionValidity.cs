using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// MCP sessions stay usable while the access token is valid or a HaloPSA refresh token remains.
/// </summary>
internal static class SessionValidity {
    internal static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal static bool IsUsable(UserTokenEntry entry, long? nowMs = null) {
        var now = nowMs ?? NowMs();
        if (IsPastMaxAge(entry, now)) {
            return false;
        }
        if (entry.ExpiresAt > now) {
            return true;
        }
        return !string.IsNullOrWhiteSpace(entry.RefreshToken);
    }

    internal static bool IsPastMaxAge(UserTokenEntry entry, long nowMs) =>
        (entry.CreatedAt > 0 && nowMs >= SessionEndsAt(entry)) || SessionVersion.IsRetired(entry.ServerVersion, McpRuntime.Version);

    internal static long SessionEndsAt(UserTokenEntry entry) =>
        entry.CreatedAt + (long)TokenLifetime.SessionMaxAge.TotalMilliseconds;

    internal static bool HasCurrentAccessToken(UserTokenEntry entry, long nowMs) => entry.AccessExpiresAt > nowMs;
}
