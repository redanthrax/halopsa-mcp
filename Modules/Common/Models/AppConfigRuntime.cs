namespace HaloPsaMcp.Modules.Common.Models;

/// <summary>
/// Runtime overrides for URLs discovered at startup (e.g. ephemeral OAuth port in stdio mode).
/// </summary>
internal static class AppConfigRuntime {
    /// <summary>
    /// When set, used instead of <see cref="AppConfig.PublicBaseUrl"/> for login links and OAuth callbacks.
    /// </summary>
    public static string? EffectivePublicBaseUrl { get; set; }

    /// <summary>True when stdio mode bound an ephemeral port because the configured port was taken.</summary>
    public static bool PortFallbackActive { get; set; }

    public static string ResolvePublicBaseUrl(AppConfig config) =>
        HasSeparatePublicBaseUrl(config) ? config.PublicBaseUrl.TrimEnd('/') : ResolveAuthBaseUrl(config);

    /// <summary>OAuth issuer and callback base URL (matches the listening port in stdio mode).</summary>
    public static string ResolveAuthBaseUrl(AppConfig config) =>
        (EffectivePublicBaseUrl ?? config.AuthBaseUrl).TrimEnd('/');

    public static bool HasSeparatePublicBaseUrl(AppConfig config) =>
        !string.IsNullOrWhiteSpace(config.PublicBaseUrl)
        && !string.Equals(config.PublicBaseUrl.TrimEnd('/'), config.AuthBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    public static string OAuthCallbackUrl(AppConfig config) =>
        $"{ResolveAuthBaseUrl(config)}/callback";
}
