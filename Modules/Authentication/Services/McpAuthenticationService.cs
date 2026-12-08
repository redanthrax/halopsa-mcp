using System.Security.Claims;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// Validates MCP session tokens against the local ITokenStore.
/// Validation is purely local — opaque mcp_ tokens are issued by us and
/// don't require a round-trip to HaloPSA. The underlying HaloPSA token
/// is exposed to downstream tool handlers via HttpContext.Items.
/// </summary>
public class McpAuthenticationService {
    public const string McpSessionIdContextKey = "mcp.session_id";
    public const string HaloPsaTokenContextKey = "mcp.halopsa_token";
    public const string HaloPsaRefreshContextKey = "mcp.halopsa_refresh";
    public const string HaloPsaExpiryContextKey = "mcp.halopsa_expiry";

    private readonly ITokenStore _storage;
    private readonly ILogger<McpAuthenticationService> _logger;

    public McpAuthenticationService(
        ITokenStore storage,
        ILogger<McpAuthenticationService> logger) {
        _storage = storage;
        _logger = logger;
    }

    /// <summary>Validates the supplied MCP session token (local lookup only).</summary>
    public Task<bool> ValidateTokenAsync(string mcpToken) => _storage.IsValidSessionAsync(mcpToken);

    public async Task<(bool IsValid, bool FromCache)> ValidateTokenWithCacheInfoAsync(string mcpToken) {
        // Always "from cache" — local lookup, no remote call ever made.
        return (await _storage.IsValidSessionAsync(mcpToken).ConfigureAwait(false), true);
    }

    /// <summary>Records the MCP session and HaloPSA tokens in the request context.</summary>
    public void StoreSessionInContext(HttpContext context, string sessionId, string haloPsaToken, string? refreshToken, long? expiresAt) {
        context.Items[McpSessionIdContextKey] = sessionId;
        context.Items[HaloPsaTokenContextKey] = haloPsaToken;
        context.Items[HaloPsaRefreshContextKey] = refreshToken;
        context.Items[HaloPsaExpiryContextKey] = expiresAt;
        // The MCP SDK binds stateful sessions to this claim and rejects other callers with 403.
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, sessionId)], authenticationType: "McpBearer"));
    }

    public string? GetSessionIdFromContext(HttpContext context) =>
        context.Items[McpSessionIdContextKey] as string;

    public string? GetTokenFromContext(HttpContext context) =>
        context.Items[HaloPsaTokenContextKey] as string;

    public string? GetRefreshTokenFromContext(HttpContext context) =>
        context.Items[HaloPsaRefreshContextKey] as string;

    public long? GetTokenExpiryFromContext(HttpContext context) =>
        context.Items[HaloPsaExpiryContextKey] as long?;

    /// <summary>
    /// Update token info in context after a refresh. Note this only updates the
    /// in-flight HttpContext; persistence is done by HaloPsaClientFactory.
    /// </summary>
    public void StoreTokenInContext(HttpContext context, string newHaloAccess, string? newRefresh, long? newExpiresAt) {
        context.Items[HaloPsaTokenContextKey] = newHaloAccess;
        context.Items[HaloPsaRefreshContextKey] = newRefresh;
        context.Items[HaloPsaExpiryContextKey] = newExpiresAt;
    }

    /// <summary>Revokes an MCP session so the bearer token is no longer accepted.</summary>
    public async Task<bool> InvalidateTokenAsync(string token) {
        var entry = await _storage.GetTokenAsync(token).ConfigureAwait(false);
        var removed = entry is not null && await _storage.InvalidateSessionAsync(entry.SessionId).ConfigureAwait(false);
        if (removed) {
            _logger.LogInformation("MCP session revoked | mcpToken={Hint}", SecretRedactor.Hint(token));
        } else {
            _logger.LogDebug("InvalidateToken — session not found | mcpToken={Hint}", SecretRedactor.Hint(token));
        }
        return removed;
    }
}
