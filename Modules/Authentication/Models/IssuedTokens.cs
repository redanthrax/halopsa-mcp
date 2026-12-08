namespace HaloPsaMcp.Modules.Authentication.Models;

/// <summary>MCP access/refresh pair handed to a client; stores keep only their hashes.</summary>
public sealed record IssuedTokens(string SessionId, string AccessToken, string RefreshToken, long AccessExpiresAt);
