using HaloPsaMcp.Modules.Authentication.Models;

namespace HaloPsaMcp.Modules.Authentication.Services;

/// <summary>
/// Pluggable session store for opaque MCP tokens (mcp_*) and their upstream HaloPSA pairs.
/// File-backed for single-instance deployments; Redis for multi-replica HTTP/Kubernetes.
/// </summary>
public interface ITokenStore : IDisposable {
    /// <summary>Human-readable backend id for logs and health checks (e.g. "file", "redis").</summary>
    string Backend { get; }

    Task<(string AccessToken, string RefreshToken)> CreateSessionAsync(
        string haloPsaAccess, string? haloPsaRefresh, long expiresAt);

    Task<UserTokenEntry?> GetTokenAsync(string mcpToken, CancellationToken cancellationToken = default);
    Task<UserTokenEntry?> GetDefaultTokenAsync(CancellationToken cancellationToken = default);
    Task<KeyValuePair<string, UserTokenEntry>?> GetDefaultSessionAsync(CancellationToken cancellationToken = default);
    Task<bool> IsValidSessionAsync(string mcpToken, CancellationToken cancellationToken = default);

    Task UpdateSessionTokensAsync(
        string mcpToken, string newHaloAccess, string newHaloRefresh, long newExpiresAt);

    Task<KeyValuePair<string, UserTokenEntry>?> FindByRefreshTokenAsync(string mcpRefresh, CancellationToken cancellationToken = default);

    Task<string> RotateRefreshTokenAsync(
        string mcpAccessToken, string newHaloAccess, string newHaloRefresh, long newExpiresAt);

    Task<bool> InvalidateSessionAsync(string mcpToken);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
    Task<bool> HasValidTokensAsync(CancellationToken cancellationToken = default);
    Task<int> GetSessionCountAsync(CancellationToken cancellationToken = default);
    Task<int> GetActiveSessionCountAsync(CancellationToken cancellationToken = default);

    ValueTask<bool> CheckHealthAsync(CancellationToken cancellationToken = default);
}
