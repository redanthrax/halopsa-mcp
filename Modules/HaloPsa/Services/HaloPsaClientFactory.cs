using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.HaloPsa.Models;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

/// <summary>
/// Factory for creating HaloPsaClient instances with per-user tokens.
/// Resolves the active session from HttpContext (HTTP mode) or
/// ITokenStore.GetDefaultToken (stdio mode). On refresh both the
/// in-flight HttpContext and the persistent ITokenStore are updated.
/// </summary>
public class HaloPsaClientFactory {
    private const string HttpClientName = "halopsa";

    private readonly HaloPsaConfig _baseConfig;
    private readonly McpAuthenticationService _authService;
    private readonly ITokenStore _tokenStorage;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly HaloPsaTokenRefresher _tokenRefresher;
    private readonly ILoggerFactory _loggerFactory;

    public HaloPsaClientFactory(
        HaloPsaConfig baseConfig,
        McpAuthenticationService authService,
        ITokenStore tokenStorage,
        IHttpClientFactory httpClientFactory,
        HaloPsaTokenRefresher tokenRefresher,
        ILoggerFactory loggerFactory) {
        _baseConfig = baseConfig;
        _authService = authService;
        _tokenStorage = tokenStorage;
        _httpClientFactory = httpClientFactory;
        _tokenRefresher = tokenRefresher;
        _loggerFactory = loggerFactory;
    }

    /// <summary>
    /// Build a client for the active session. Resolves the user's HaloPSA
    /// access/refresh tokens from the HTTP context if present, otherwise
    /// falls back to the stdio default session in ITokenStore.
    /// Returns null when no authenticated session is available.
    /// </summary>
    public async Task<HaloPsaClient?> CreateClientAsync(HttpContext? context, CancellationToken cancellationToken = default) {
        string? userToken = null;
        string? refreshToken = null;
        long? expiresAt = null;
        string? mcpSessionToken = null;

        if (context != null) {
            userToken = _authService.GetTokenFromContext(context);
            refreshToken = _authService.GetRefreshTokenFromContext(context);
            expiresAt = _authService.GetTokenExpiryFromContext(context);
            mcpSessionToken = _authService.GetMcpTokenFromContext(context);

            if (string.IsNullOrEmpty(userToken)) {
                var authHeader = context.Request.Headers.Authorization.ToString();
                if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
                    mcpSessionToken = authHeader.Substring(7);
                    var entry = await _tokenStorage.GetTokenAsync(mcpSessionToken, cancellationToken).ConfigureAwait(false);
                    if (entry != null) {
                        userToken = entry.AccessToken;
                        refreshToken = entry.RefreshToken;
                        expiresAt = entry.ExpiresAt;
                    }
                }
            }
        } else {
            var defaultSession = await _tokenStorage.GetDefaultSessionAsync(cancellationToken).ConfigureAwait(false);
            if (defaultSession is not null) {
                mcpSessionToken = defaultSession.Value.Key;
                userToken = defaultSession.Value.Value.AccessToken;
                refreshToken = defaultSession.Value.Value.RefreshToken;
                expiresAt = defaultSession.Value.Value.ExpiresAt;
            }
        }

        if (string.IsNullOrEmpty(userToken)) {
            return null;
        }

        var capturedMcpToken = mcpSessionToken;
        var capturedContext = context;
        var userConfig = new HaloPsaConfig {
            Url = _baseConfig.Url,
            ClientId = _baseConfig.ClientId,
            ClientSecret = _baseConfig.ClientSecret,
            DirectToken = userToken,
            DirectRefreshToken = refreshToken,
            DirectTokenExpiresAt = expiresAt,
            OnTokenRefreshed = (newToken, newRefreshToken, newExpiresAt) => {
                if (capturedContext != null) {
                    _authService.StoreTokenInContext(capturedContext, newToken, newRefreshToken, newExpiresAt);
                }
            }
        };

        return new HaloPsaClient(
            userConfig,
            _httpClientFactory.CreateClient(HttpClientName),
            _tokenRefresher,
            sessionLockKey: capturedMcpToken,
            mcpSessionToken: capturedMcpToken,
            logger: _loggerFactory.CreateLogger<HaloPsaClient>());
    }

    /// <summary>
    /// Like <see cref="CreateClientAsync"/> but throws <see cref="UnauthorizedAccessException"/>
    /// when no authenticated session is available. Used by Wolverine handlers, where
    /// the exception propagates back to the MCP tool as a "not authenticated" response.
    /// </summary>
    public async Task<HaloPsaClient> CreateClientOrThrowAsync(HttpContext? context, CancellationToken cancellationToken = default) =>
        await CreateClientAsync(context, cancellationToken).ConfigureAwait(false)
        ?? throw new UnauthorizedAccessException("No authenticated HaloPSA session");
}
