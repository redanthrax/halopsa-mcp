using System.Security.Cryptography;
using System.Text;
using HaloPsaMcp.Modules.Common.Models;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>Ties a sign-in to the browser that approved it, so a link from someone else's sign-in can't be finished here.</summary>
internal static class SignInBrowserCookie {
    private const int ValueLength = 64;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>Sets the browser's cookie, keeping a value it already has so parallel sign-ins work, and returns its hash.</summary>
    internal static string Issue(HttpContext context, AppConfig config) {
        var name = Name(config);
        var value = context.Request.Cookies[name] is { Length: ValueLength } existing && existing.All(char.IsAsciiHexDigitLower)
            ? existing
            : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(ValueLength / 2));
        context.Response.Cookies.Append(name, value, new CookieOptions {
            HttpOnly = true,
            Secure = IsHttps(config),
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = Lifetime
        });
        return Hash(value);
    }

    internal static bool Matches(HttpContext context, AppConfig config, string? expectedHash) =>
        expectedHash is not null
        && context.Request.Cookies[Name(config)] is { Length: ValueLength } value
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(value)), Encoding.ASCII.GetBytes(expectedHash));

    // Browsers accept the __Host- prefix only on Secure cookies.
    private static string Name(AppConfig config) => IsHttps(config) ? "__Host-halopsa-mcp-signin" : "halopsa-mcp-signin";

    private static bool IsHttps(AppConfig config) =>
        AppConfigRuntime.ResolveAuthBaseUrl(config).StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(value)));
}
