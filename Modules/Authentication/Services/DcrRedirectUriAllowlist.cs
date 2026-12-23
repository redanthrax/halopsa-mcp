using HaloPsaMcp.Modules.Common.Models;
namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// Optional Dynamic Client Registration redirect URI allowlist.
/// When MCP_DCR_ALLOWED_REDIRECT_URIS is set, every registered redirect_uri
/// must match a URI from that list.
/// </summary>
internal static class DcrRedirectUriAllowlist {
    private const string EnvName = "MCP_DCR_ALLOWED_REDIRECT_URIS";

    internal sealed record Policy(
        bool Enabled,
        HashSet<string> AllowedUris,
        int InvalidEntryCount) {
        /// <summary>
        /// Exact match on the normalized URI, except that an allowlisted http loopback URI matches on any port:
        /// native clients such as Claude Code listen on a random port (RFC 8252 section 7.3).
        /// </summary>
        public bool Allows(string redirectUri) {
            var normalized = RedirectUriNormalizer.Normalize(redirectUri);
            if (AllowedUris.Contains(normalized)) {
                return true;
            }
            return Uri.TryCreate(normalized, UriKind.Absolute, out var parsed)
                && parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback
                && AllowedUris.Contains(RedirectUriNormalizer.Normalize(new UriBuilder(parsed) { Port = -1 }.Uri.ToString()));
        }
    }

    internal static Policy Resolve() {
        var raw = AppSettings.Get(EnvName);
        if (string.IsNullOrWhiteSpace(raw)) {
            return new Policy(false, [], 0);
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        var invalid = 0;

        foreach (var candidate in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed)) {
                invalid++;
                continue;
            }

            var isHttps = string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase);
            var isLoopbackHttp = string.Equals(parsed.Scheme, "http", StringComparison.OrdinalIgnoreCase) && parsed.IsLoopback;
            if (!isHttps && !isLoopbackHttp) {
                invalid++;
                continue;
            }

            if (candidate.Contains('?', StringComparison.Ordinal) || candidate.Contains('#', StringComparison.Ordinal)) {
                invalid++;
                continue;
            }

            allowed.Add(RedirectUriNormalizer.Normalize(candidate));
        }

        return new Policy(true, allowed, invalid);
    }
}
