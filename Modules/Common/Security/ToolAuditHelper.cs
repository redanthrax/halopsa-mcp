using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;

namespace HaloPsaMcp.Modules.Common.Security;

internal static class ToolAuditHelper {
    public static string HashArgs(object? args) {
        if (args is null) {
            return "none";
        }
        try {
            var json = JsonSerializer.Serialize(args);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
            return Convert.ToHexString(hash)[..16].ToLowerInvariant();
        } catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException) {
            return "unhashable";
        }
    }

    public static string? ResolveUserHint(HttpContext? httpContext, ITokenStore tokenStore) {
        if (httpContext is null) {
            return "stdio";
        }
        if (httpContext.Items[McpAuthenticationService.McpSessionIdContextKey] is string sessionId) {
            return "session:" + SecretRedactor.Hint(sessionId);
        }
        var auth = httpContext.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
            return SecretRedactor.Hint(auth["Bearer ".Length..]);
        }
        return "anonymous";
    }
}
