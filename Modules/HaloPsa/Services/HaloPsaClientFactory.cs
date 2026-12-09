using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.HaloPsa.Caching;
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
    private readonly HaloPsaReadCache? _readCache;

    public HaloPsaClientFactory(
        HaloPsaConfig baseConfig,
        McpAuthenticationService authService,
        ITokenStore tokenStorage,
        IHttpClientFactory httpClientFactory,
        HaloPsaTokenRefresher tokenRefresher,
        ILoggerFactory loggerFactory,
        HaloPsaReadCache? readCache = null) {
        _baseConfig = baseConfig;
        _authService = authService;
        _tokenStorage = tokenStorage;
        _httpClientFactory = httpClientFactory;
        _tokenRefresher = tokenRefresher;
        _loggerFactory = loggerFactory;
        _readCache = readCache;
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
        string? sessionId = null;

        if (context != null) {
            userToken = _authService.GetTokenFromContext(context);
            refreshToken = _authService.GetRefreshTokenFromContext(context);
            expiresAt = _authService.GetTokenExpiryFromContext(context);
            sessionId = _authService.GetSessionIdFromContext(context);

            if (string.IsNullOrEmpty(userToken)) {
                var authHeader = context.Request.Headers.Authorization.ToString();
                if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
                    var entry = await _tokenStorage.GetTokenAsync(authHeader.Substring(7), cancellationToken).ConfigureAwait(false);
                    if (entry != null) {
                        sessionId = entry.SessionId;
                        userToken = entry.AccessToken;
                        refreshToken = entry.RefreshToken;
                        expiresAt = entry.ExpiresAt;
                    }
                }
            }
        } else {
            var defaultSession = await _tokenStorage.GetDefaultTokenAsync(cancellationToken).ConfigureAwait(false);
            if (defaultSession is not null) {
                sessionId = defaultSession.SessionId;
                userToken = defaultSession.AccessToken;
                refreshToken = defaultSession.RefreshToken;
                expiresAt = defaultSession.ExpiresAt;
            }
        }

        if (string.IsNullOrEmpty(userToken)) {
            return null;
        }

        var capturedSessionId = sessionId;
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
            sessionLockKey: capturedSessionId,
            sessionId: capturedSessionId,
            logger: _loggerFactory.CreateLogger<HaloPsaClient>(),
            readCache: _readCache);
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
