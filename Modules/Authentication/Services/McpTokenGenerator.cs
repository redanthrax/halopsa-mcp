using System.Security.Cryptography;

namespace HaloPsaMcp.Modules.Authentication.Services;

internal static class McpTokenGenerator {
    public static string GenerateMcpToken() => GenerateOpaque(SessionTokens.AccessTokenPrefix);

    public static string GenerateMcpRefreshToken() => GenerateOpaque(SessionTokens.RefreshTokenPrefix);

    public static string GenerateSessionId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private static string GenerateOpaque(string prefix) {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        var b64 = Convert.ToBase64String(bytes)
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return prefix + b64;
    }
}
