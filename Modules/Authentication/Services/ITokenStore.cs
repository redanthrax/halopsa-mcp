using HaloPsaMcp.Modules.Authentication.Models;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// Pluggable session store for opaque MCP tokens (mcp_*) and their upstream HaloPSA pairs.
/// File-backed for single-instance deployments; Redis for multi-replica HTTP/Kubernetes.
/// </summary>
public interface ITokenStore : IDisposable {
    /// <summary>Human-readable backend id for logs and health checks (e.g. "file", "redis").</summary>
    string Backend { get; }

    /// <summary>
    /// Creates an MCP session. <c>desktop</c> is true only for the desktop /login page: in stdio mode the server acts as a desktop
    /// session, never one created through the localhost OAuth endpoints, which any local program can drive.
    /// </summary>
    Task<IssuedTokens> CreateSessionAsync(string haloPsaAccess, string? haloPsaRefresh, long expiresAt, string? clientId = null, bool desktop = false);

    /// <summary>Resolves an MCP bearer token; null when it is unknown, rotated away or past its lifetime.</summary>
    Task<UserTokenEntry?> GetTokenAsync(string mcpToken, CancellationToken cancellationToken = default);

    Task<UserTokenEntry?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<UserTokenEntry?> GetDefaultTokenAsync(CancellationToken cancellationToken = default);
    Task<bool> IsValidSessionAsync(string mcpToken, CancellationToken cancellationToken = default);

    Task UpdateSessionTokensAsync(
        string sessionId, string newHaloAccess, string newHaloRefresh, long newExpiresAt);

    /// <summary>
    /// Atomically consumes an MCP refresh token and issues a new access/refresh pair. Presenting a
    /// refresh token that was already consumed revokes its session.
    /// </summary>
    Task<RefreshRedemption> RedeemRefreshTokenAsync(string mcpRefresh, CancellationToken cancellationToken = default);

    Task<bool> InvalidateSessionAsync(string sessionId);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
    Task<bool> HasValidTokensAsync(CancellationToken cancellationToken = default);
    Task<int> GetSessionCountAsync(CancellationToken cancellationToken = default);
    Task<int> GetActiveSessionCountAsync(CancellationToken cancellationToken = default);

    ValueTask<bool> CheckHealthAsync(CancellationToken cancellationToken = default);
}
