using System.Security.Cryptography;
using System.Text;
using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Authentication.Services;

internal static class SessionTokens {
    internal const string AccessTokenPrefix = "mcp_";
    internal const string RefreshTokenPrefix = "mcr_";

    internal static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal static IssuedTokens Issue(string sessionId, long nowMs) => new(
        sessionId,
        McpTokenGenerator.GenerateMcpToken(),
        McpTokenGenerator.GenerateMcpRefreshToken(),
        nowMs + (long)TokenLifetime.AccessTokenTtl.TotalMilliseconds);

    internal static UserTokenEntry NewSession(
        string haloPsaAccess, string? haloPsaRefresh, long expiresAt, long nowMs, out IssuedTokens issued) {
        issued = Issue(McpTokenGenerator.GenerateSessionId(), nowMs);
        return Apply(new UserTokenEntry {
            AccessToken = haloPsaAccess,
            RefreshToken = haloPsaRefresh ?? string.Empty,
            ExpiresAt = expiresAt,
            CreatedAt = nowMs,
            ServerVersion = McpRuntime.Version
        }, issued);
    }

    internal static UserTokenEntry Apply(UserTokenEntry entry, IssuedTokens issued) => entry with {
        SessionId = issued.SessionId,
        AccessTokenHash = Hash(issued.AccessToken),
        AccessExpiresAt = issued.AccessExpiresAt,
        McpRefreshTokenHash = Hash(issued.RefreshToken),
        LegacyMcpRefreshToken = null
    };

    internal static UserTokenEntry MigrateLegacy(UserTokenEntry legacy, string rawAccessToken, long nowMs) => legacy with {
        SessionId = McpTokenGenerator.GenerateSessionId(),
        CreatedAt = nowMs,
        AccessExpiresAt = nowMs + (long)TokenLifetime.AccessTokenTtl.TotalMilliseconds,
        AccessTokenHash = Hash(rawAccessToken),
        McpRefreshTokenHash = string.IsNullOrEmpty(legacy.LegacyMcpRefreshToken)
            ? null
            : Hash(legacy.LegacyMcpRefreshToken),
        LegacyMcpRefreshToken = null
    };
}
