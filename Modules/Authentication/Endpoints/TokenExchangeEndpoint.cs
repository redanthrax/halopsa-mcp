using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using Microsoft.AspNetCore.Mvc;

namespace HaloPsaMcp.Modules.Authentication.Endpoints;

/// <summary>
/// OAuth 2.1 token endpoint. Supports up to three grants:
/// - authorization_code: completes the PKCE flow and issues an opaque MCP session token (mcp_xxx).
/// - refresh_token: rotates the session's mcp_ access and mcr_ refresh tokens and refreshes the
///   underlying HaloPSA tokens.
/// - client_credentials (opt-in): authenticates a headless external service/runner and issues a
///   short-lived opaque MCP session token backed by a HaloPSA client-credentials token.
/// In every case the HaloPSA access/refresh tokens stay server-side.
/// </summary>
internal static class TokenExchangeEndpoint {
    public static void MapTokenExchange(this IEndpointRouteBuilder app) {
        app.MapPost("/token", TokenExchange)
            .DisableAntiforgery()
            .RequireRateLimiting("oauth");
    }

    private static async Task<IResult> TokenExchange(
        HttpContext http,
        AppConfig config,
        HaloPsaConfig haloConfig,
        ITokenStore tokenStorage,
        IOAuthFlowStore flowStore,
        HaloPsaTokenRefresher tokenRefresher,
        IHttpClientFactory httpClientFactory,
        ClientCredentialsOptions clientCredentials,
        ILogger<TokenMarker> logger,
        [FromForm] string? grant_type,
        [FromForm] string? code,
        [FromForm] string? code_verifier,
        [FromForm] string? refresh_token,
        [FromForm] string? client_id,
        [FromForm] string? client_secret,
        [FromForm] string? redirect_uri,
        [FromForm] string? resource) {
        return (grant_type ?? "authorization_code") switch {
            "authorization_code" => await HandleAuthorizationCode(
                config, tokenStorage, flowStore, logger, code, code_verifier, client_id, redirect_uri, resource)
                .ConfigureAwait(false),
            "refresh_token" => await HandleRefreshToken(
                config, tokenStorage, tokenRefresher, logger, refresh_token, client_id, resource)
                .ConfigureAwait(false),
            "client_credentials" => await HandleClientCredentials(
                http, config, haloConfig, tokenStorage, httpClientFactory, clientCredentials, logger,
                client_id, client_secret, resource)
                .ConfigureAwait(false),
            _ => Results.BadRequest(new {
                error = "unsupported_grant_type",
                error_description = $"grant_type '{grant_type}' is not supported"
            })
        };
    }

    private static async Task<IResult> HandleAuthorizationCode(
        AppConfig config,
        ITokenStore tokenStorage,
        IOAuthFlowStore flowStore,
        ILogger logger,
        string? code,
        string? code_verifier,
        string? client_id,
        string? redirect_uri,
        string? resource) {
        if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(code_verifier)) {
            return Results.BadRequest(new {
                error = "invalid_request", error_description = "Missing code or code_verifier"
            });
        }

        if (!OAuthResourceValidation.IsValid(config, resource)) {
            return Results.BadRequest(new {
                error = "invalid_target",
                error_description = "Requested resource is not supported by this authorization server"
            });
        }

        if (!flowStore.TryRemoveCompleted(code, out var completed) || completed is null ||
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > completed.Expires) {
            logger.LogWarning("Token rejected — code expired/unknown | codeHint={CodeHint}",
                SecretRedactor.Hint(code));
            return Results.BadRequest(new {
                error = "invalid_grant", error_description = "Code expired or unknown"
            });
        }

        if (!string.IsNullOrEmpty(completed.ClientId) &&
            !string.Equals(client_id, completed.ClientId, StringComparison.Ordinal)) {
            logger.LogWarning("Token rejected — client_id mismatch | codeHint={CodeHint}",
                SecretRedactor.Hint(code));
            return Results.BadRequest(new {
                error = "invalid_grant", error_description = "client_id mismatch"
            });
        }

        if (!string.IsNullOrEmpty(completed.ClientRedirectUri) && !string.IsNullOrEmpty(redirect_uri) &&
            !string.Equals(
                RedirectUriNormalizer.Normalize(redirect_uri),
                completed.ClientRedirectUri,
                StringComparison.Ordinal)) {
            logger.LogWarning("Token rejected — redirect_uri mismatch | codeHint={CodeHint}",
                SecretRedactor.Hint(code));
            return Results.BadRequest(new {
                error = "invalid_grant", error_description = "redirect_uri mismatch"
            });
        }

        var boundResource = completed.Resource ?? OAuthResourceValidation.ExpectedResource(config);
        if (!string.IsNullOrEmpty(resource) &&
            !string.Equals(
                OAuthResourceValidation.NormalizeResourceUri(resource),
                OAuthResourceValidation.NormalizeResourceUri(boundResource),
                StringComparison.OrdinalIgnoreCase)) {
            return Results.BadRequest(new {
                error = "invalid_grant", error_description = "resource mismatch"
            });
        }

        var challenge = PkceHelper.GenerateCodeChallenge(code_verifier);
        if (challenge != completed.ClientCodeChallenge) {
            logger.LogWarning("Token rejected — PKCE mismatch | codeHint={CodeHint}",
                SecretRedactor.Hint(code));
            return Results.BadRequest(new {
                error = "invalid_grant", error_description = "PKCE verification failed"
            });
        }

        var expiresAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (completed.ExpiresIn - 60) * 1000;
        var issued = await tokenStorage.CreateSessionAsync(
            completed.AccessToken, completed.RefreshToken, expiresAt, completed.ClientId).ConfigureAwait(false);

        return Results.Ok(new {
            access_token = issued.AccessToken,
            token_type = "Bearer",
            expires_in = AccessTokenExpiresIn,
            refresh_token = issued.RefreshToken,
            resource = boundResource
        });
    }

    private static async Task<IResult> HandleRefreshToken(
        AppConfig config,
        ITokenStore tokenStorage,
        HaloPsaTokenRefresher tokenRefresher,
        ILogger logger,
        string? refresh_token,
        string? client_id,
        string? resource) {
        if (string.IsNullOrEmpty(refresh_token)) {
            return Results.BadRequest(new {
                error = "invalid_request", error_description = "Missing refresh_token"
            });
        }

        if (!OAuthResourceValidation.IsValid(config, resource)) {
            return Results.BadRequest(new {
                error = "invalid_target",
                error_description = "Requested resource is not supported by this authorization server"
            });
        }

        // One-time-use rotation: the supplied refresh_token is now invalid; client
        // must use the new value we return.
        var redemption = await tokenStorage.RedeemRefreshTokenAsync(refresh_token).ConfigureAwait(false);
        if (redemption is not { Status: RefreshRedemptionStatus.Rotated, Tokens: { } tokens, Session: { } session }) {
            switch (redemption.Status) {
                case RefreshRedemptionStatus.Reused:
                    logger.LogWarning("Refresh token reuse detected; session revoked | mcr={Hint}",
                        SecretRedactor.Hint(refresh_token));
                    return InvalidGrant("Unknown or already-rotated refresh token");
                case RefreshRedemptionStatus.SessionExpired:
                    logger.LogInformation("Refresh rejected — session exceeded its maximum age | mcr={Hint}",
                        SecretRedactor.Hint(refresh_token));
                    return InvalidGrant("Session expired; sign in again");
                default:
                    logger.LogWarning("Refresh rejected — unknown refresh token | mcr={Hint}",
                        SecretRedactor.Hint(refresh_token));
                    return InvalidGrant("Unknown or already-rotated refresh token");
            }
        }

        // Public clients must send client_id when refreshing (RFC 6749 3.2.1).
        if (session.ClientId is { } issuedTo && !string.Equals(client_id, issuedTo, StringComparison.Ordinal)) {
            await tokenStorage.InvalidateSessionAsync(session.SessionId).ConfigureAwait(false);
            logger.LogWarning("Refresh token presented by another client; session revoked | mcr={Hint}",
                SecretRedactor.Hint(refresh_token));
            return InvalidGrant("The refresh token was issued to a different client; sign in again");
        }

        if (!SessionValidity.IsUsable(session) || string.IsNullOrWhiteSpace(session.RefreshToken)) {
            await tokenStorage.InvalidateSessionAsync(session.SessionId).ConfigureAwait(false);
            return InvalidGrant("Session has no upstream refresh token");
        }

        try {
            await tokenRefresher.RefreshSessionAsync(session).ConfigureAwait(false);
        } catch (HttpRequestException) {
            // EnsureFreshAsync invalidates on failure; keep an explicit revoke for safety.
            await tokenStorage.InvalidateSessionAsync(session.SessionId).ConfigureAwait(false);
            logger.LogError("HaloPSA refresh failed for MCP session | mcp={Hint}",
                SecretRedactor.Hint(tokens.AccessToken));
            return InvalidGrant("HaloPSA rejected the refresh token");
        }

        logger.LogInformation("Refresh OK | mcp={Hint} expiresIn={Seconds}s",
            SecretRedactor.Hint(tokens.AccessToken), AccessTokenExpiresIn);

        return Results.Ok(new {
            access_token = tokens.AccessToken,
            token_type = "Bearer",
            expires_in = AccessTokenExpiresIn,
            refresh_token = tokens.RefreshToken,
            resource = OAuthResourceValidation.BindResource(config, resource)
        });
    }

    private static async Task<IResult> HandleClientCredentials(
        HttpContext http,
        AppConfig config,
        HaloPsaConfig haloConfig,
        ITokenStore tokenStorage,
        IHttpClientFactory httpClientFactory,
        ClientCredentialsOptions options,
        ILogger logger,
        string? formClientId,
        string? formClientSecret,
        string? resource) {
        if (!options.Enabled) {
            return Results.BadRequest(new {
                error = "unsupported_grant_type",
                error_description = "grant_type 'client_credentials' is not enabled on this server"
            });
        }

        if (!OAuthResourceValidation.IsValid(config, resource)) {
            return Results.BadRequest(new {
                error = "invalid_target",
                error_description = "Requested resource is not supported by this authorization server"
            });
        }

        var authHeader = http.Request.Headers.Authorization.ToString();
        var hasBasicHeader = !string.IsNullOrEmpty(authHeader);
        if (hasBasicHeader && !string.IsNullOrEmpty(formClientSecret)) {
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "Multiple client authentication methods are not allowed"
            });
        }

        bool authenticated;
        if (hasBasicHeader) {
            authenticated = TryAuthenticateBasic(authHeader, options);
            if (!authenticated) {
                http.Response.Headers.WWWAuthenticate = "Basic realm=\"halopsa-mcp\"";
                logger.LogWarning("client_credentials rejected — invalid Basic credentials");
                return InvalidClient();
            }
        } else {
            authenticated = options.VerifyClient(formClientId, formClientSecret);
            if (!authenticated) {
                logger.LogWarning("client_credentials rejected — invalid form credentials");
                return InvalidClient();
            }
        }

        var tokenUrl = $"{haloConfig.Url.TrimEnd('/')}/auth/token?tenant={Uri.EscapeDataString(haloConfig.GetTenant())}";
        using var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl) {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["grant_type"] = "client_credentials",
                ["client_id"] = options.HaloClientId,
                ["client_secret"] = options.HaloClientSecret,
                ["scope"] = options.HaloScopes
            })
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        TokenResponse? haloToken;
        try {
            var httpClient = httpClientFactory.CreateClient("halopsa");
            using var response = await httpClient.SendAsync(request, http.RequestAborted).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("client_credentials upstream HaloPSA token exchange failed | status={Status}",
                    (int)response.StatusCode);
                return Results.Json(new {
                    error = "server_error",
                    error_description = "Upstream HaloPSA token exchange failed"
                }, statusCode: StatusCodes.Status502BadGateway);
            }
            haloToken = await response.Content.ReadFromJsonAsync<TokenResponse>(http.RequestAborted).ConfigureAwait(false);
        } catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException { InnerException: TimeoutException }) {
            logger.LogWarning("client_credentials upstream HaloPSA token exchange error | error={Error}", ex.GetType().Name);
            return Results.Json(new {
                error = "server_error",
                error_description = "Upstream HaloPSA token exchange failed"
            }, statusCode: StatusCodes.Status502BadGateway);
        }

        if (haloToken is null || string.IsNullOrWhiteSpace(haloToken.access_token)) {
            logger.LogWarning("client_credentials upstream HaloPSA returned empty access_token");
            return Results.Json(new {
                error = "server_error",
                error_description = "Upstream HaloPSA returned no access token"
            }, statusCode: StatusCodes.Status502BadGateway);
        }

        var haloLifetimeSeconds = haloToken.expires_in > 60 ? haloToken.expires_in - 60 : Math.Max(1, haloToken.expires_in);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var expiresAt = nowMs + haloLifetimeSeconds * 1000L;
        var issued = await tokenStorage.CreateSessionAsync(haloToken.access_token, "", expiresAt).ConfigureAwait(false);
        var effectiveExpiresIn = Math.Min(AccessTokenExpiresIn, haloLifetimeSeconds);

        logger.LogInformation("client_credentials OK | mcp={Hint} expiresIn={Seconds}s",
            SecretRedactor.Hint(issued.AccessToken), effectiveExpiresIn);

        return Results.Ok(new {
            access_token = issued.AccessToken,
            token_type = "Bearer",
            expires_in = effectiveExpiresIn,
            resource = OAuthResourceValidation.BindResource(config, resource)
        });
    }

    private static bool TryAuthenticateBasic(string authorization, ClientCredentialsOptions options) {
        if (!AuthenticationHeaderValue.TryParse(authorization, out var header) ||
            !string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(header.Parameter)) {
            return false;
        }
        string decoded;
        try {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter));
        } catch (FormatException) {
            return false;
        }
        var separator = decoded.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0) {
            return false;
        }
        var rawId = decoded[..separator];
        var rawSecret = decoded[(separator + 1)..];
        if (options.VerifyClient(rawId, rawSecret)) {
            return true;
        }
        // RFC 6749 §2.3.1 allows application/x-www-form-urlencoded Basic credentials.
        var decodedId = TryFormUnescape(rawId);
        var decodedSecret = TryFormUnescape(rawSecret);
        return decodedId is not null && decodedSecret is not null && options.VerifyClient(decodedId, decodedSecret);
    }

    private static string? TryFormUnescape(string value) {
        try {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        } catch (UriFormatException) {
            return null;
        }
    }

    private static IResult InvalidClient() =>
        Results.Json(new {
            error = "invalid_client",
            error_description = "Invalid client credentials"
        }, statusCode: StatusCodes.Status401Unauthorized);

    private static int AccessTokenExpiresIn => (int)TokenLifetime.AccessTokenTtl.TotalSeconds;

    private static IResult InvalidGrant(string description) =>
        Results.BadRequest(new { error = "invalid_grant", error_description = description });

    internal sealed class TokenMarker { }
}
