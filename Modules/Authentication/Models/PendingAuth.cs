using HaloPsaMcp.Modules.Authentication.Services;

namespace HaloPsaMcp.Modules.Authentication.Models;

/// <summary>
/// Tracks a pending OAuth authorization flow, including PKCE verifier and client redirect info.
/// </summary>
internal sealed record PendingAuth : IExpiring {
    public required string HaloPsaVerifier { get; init; }
    public required string ClientRedirectUri { get; init; }
    public string? ClientState { get; init; }
    public required string ClientCodeChallenge { get; init; }
    public required string ClientCode { get; init; }
    public required long Expires { get; init; }
    public bool IsDirectLogin { get; init; }
    public bool Approved { get; init; }
    public string? BrowserHash { get; init; }
    /// <summary>OAuth client_id of the requesting MCP client (DCR-issued).</summary>
    public string? ClientId { get; init; }
    /// <summary>RFC 8707 resource indicator bound at authorize time.</summary>
    public string? Resource { get; init; }
}
