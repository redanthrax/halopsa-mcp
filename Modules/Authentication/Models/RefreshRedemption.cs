namespace HaloPsaMcp.Modules.Authentication.Models;

public enum RefreshRedemptionStatus {
    Rotated,
    Unknown,
    Reused,
    SessionExpired
}

/// <summary>Outcome of redeeming an MCP refresh token; Tokens and Session are set only when Rotated.</summary>
public sealed record RefreshRedemption(
    RefreshRedemptionStatus Status,
    IssuedTokens? Tokens = null,
    UserTokenEntry? Session = null);
