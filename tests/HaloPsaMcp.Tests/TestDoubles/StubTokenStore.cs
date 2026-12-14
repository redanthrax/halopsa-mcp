using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;

namespace HaloPsaMcp.Tests.TestDoubles;

internal sealed class StubTokenStore : ITokenStore {
    public string Backend => "stub";

    public Task<IssuedTokens> CreateSessionAsync(string haloPsaAccess, string? haloPsaRefresh, long expiresAt) =>
        Task.FromResult(new IssuedTokens("s", "mcp_1", "mcr_1", expiresAt));

    public Task<UserTokenEntry?> GetTokenAsync(string mcpToken, CancellationToken cancellationToken = default) =>
        Task.FromResult<UserTokenEntry?>(null);

    public Task<UserTokenEntry?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<UserTokenEntry?>(null);

    public Task<UserTokenEntry?> GetDefaultTokenAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<UserTokenEntry?>(null);

    public Task<bool> IsValidSessionAsync(string mcpToken, CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public Task UpdateSessionTokensAsync(string sessionId, string newHaloAccess, string newHaloRefresh, long newExpiresAt) =>
        Task.CompletedTask;

    public Task<RefreshRedemption> RedeemRefreshTokenAsync(string mcpRefresh, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RefreshRedemption(RefreshRedemptionStatus.Unknown, null, null));

    public Task<bool> InvalidateSessionAsync(string sessionId) =>
        Task.FromResult(true);

    public Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(0);

    public Task<bool> HasValidTokensAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);

    public Task<int> GetSessionCountAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(1);

    public Task<int> GetActiveSessionCountAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(1);

    public ValueTask<bool> CheckHealthAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(true);

    public void Dispose() { }
}
