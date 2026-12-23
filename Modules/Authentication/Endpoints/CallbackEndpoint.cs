using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Models;
using Microsoft.AspNetCore.Mvc;

namespace HaloPsaMcp.Modules.Authentication.Endpoints;

/// <summary>
/// OAuth 2.1 callback endpoint — exchanges HaloPSA code for tokens, then
/// either redirects the MCP client to its registered redirect_uri (with
/// our short-lived authorization code) or, for direct browser login,
/// creates an MCP session immediately.
/// </summary>
internal static class CallbackEndpoint {
    public static void MapCallback(this IEndpointRouteBuilder app) {
        app.MapGet("/callback", Callback)
            .RequireRateLimiting("oauth");
    }

    private static async Task<IResult> Callback(
        AppConfig config,
        HaloPsaConfig haloPsaConfig,
        IHttpClientFactory httpClientFactory,
        ITokenStore tokenStorage,
        IOAuthFlowStore flowStore,
        ILogger<CallbackMarker> logger,
        HttpContext context,
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error) {
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code) || string.IsNullOrEmpty(state)) {
            logger.LogWarning("Callback rejected — error={Error} stateHint={StateHint}",
                LogValue.Clean(error), SecretRedactor.Hint(state));
            return LoginPages.Failed(context, "HaloPSA refused the sign-in, or it was cancelled. Try connecting again.", StatusCodes.Status400BadRequest);
        }

        if (!flowStore.TryRemovePending(state, out var pending) || pending is null ||
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > pending.Expires) {
            logger.LogWarning("Callback rejected — state expired/unknown | stateHint={StateHint}",
                SecretRedactor.Hint(state));
            return LoginPages.Failed(context, "This sign-in expired or was already used. Try connecting again.", StatusCodes.Status400BadRequest);
        }

        if (!pending.IsDirectLogin
            && (!pending.Approved || !SignInBrowserCookie.Matches(context, config, pending.BrowserHash))) {
            logger.LogWarning("Callback rejected — not approved in this browser | stateHint={StateHint}", SecretRedactor.Hint(state));
            return ConsentPage.Failed(context);
        }

        var httpClient = httpClientFactory.CreateClient();
        var tokenUrl = $"{haloPsaConfig.Url}/auth/token?tenant={Uri.EscapeDataString(haloPsaConfig.GetTenant())}";
        var parameters = new Dictionary<string, string> {
            ["grant_type"] = "authorization_code",
            ["client_id"] = haloPsaConfig.ClientId,
            ["redirect_uri"] = AppConfigRuntime.OAuthCallbackUrl(config),
            ["code"] = code,
            ["code_verifier"] = pending.HaloPsaVerifier,
            ["scope"] = "all offline_access"
        };
        if (!string.IsNullOrEmpty(haloPsaConfig.ClientSecret)) {
            parameters["client_secret"] = haloPsaConfig.ClientSecret;
        }

        try {
            using var form = new FormUrlEncodedContent(parameters);
            using var response = await httpClient.PostAsync(tokenUrl, form).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) {
                var errorBytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                logger.LogError(
                    "HaloPSA token exchange failed | status={Status} bodyBytes={BodyBytes}",
                    response.StatusCode, errorBytes.Length);
                return LoginPages.Failed(
                    context,
                    $"HaloPSA didn't accept the sign-in (status {(int)response.StatusCode}). Try again, or ask your administrator to check the server's HaloPSA settings.",
                    (int)response.StatusCode);
            }

            var tokenData = await response.Content.ReadFromJsonAsync<TokenResponse>().ConfigureAwait(false)
                ?? throw new InvalidOperationException("Invalid token response");
            var expiresIn = tokenData.expires_in > 0 ? tokenData.expires_in : 3600;
            var expiresAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (expiresIn - 60) * 1000;

            if (pending.IsDirectLogin) {
                // Direct browser login — replace the prior default session so stale MCP
                // bearer tokens stop working after the user re-authenticates in the browser.
                var prior = await tokenStorage.GetDefaultTokenAsync().ConfigureAwait(false);
                if (prior is not null) {
                    await tokenStorage.InvalidateSessionAsync(prior.SessionId).ConfigureAwait(false);
                    logger.LogInformation(
                        "Direct login replaced prior session | prior={Hint}",
                        SecretRedactor.Hint(prior.SessionId));
                }

                var issued = await tokenStorage.CreateSessionAsync(
                    tokenData.access_token, tokenData.refresh_token, expiresAt, desktop: true).ConfigureAwait(false);
                logger.LogInformation("Direct login OK | mcpToken={Hint}", SecretRedactor.Hint(issued.AccessToken));
                return Results.Redirect(pending.ClientRedirectUri);
            }

            // MCP-client flow: stash HaloPSA tokens behind a short-lived authorization code
            flowStore.AddCompleted(pending.ClientCode, new CompletedAuth {
                AccessToken = tokenData.access_token,
                RefreshToken = tokenData.refresh_token ?? string.Empty,
                ExpiresIn = expiresIn,
                ClientCodeChallenge = pending.ClientCodeChallenge,
                ClientId = pending.ClientId,
                ClientRedirectUri = pending.ClientRedirectUri,
                Resource = pending.Resource,
                Expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10 * 60 * 1000
            });

            var redirectUri = new UriBuilder(pending.ClientRedirectUri);
            var query = System.Web.HttpUtility.ParseQueryString(redirectUri.Query);
            query["code"] = pending.ClientCode;
            if (!string.IsNullOrEmpty(pending.ClientState)) {
                query["state"] = pending.ClientState;
            }
            redirectUri.Query = query.ToString();

            logger.LogInformation("Callback OK | client={ClientId} codeHint={CodeHint}",
                SecretRedactor.Hint(pending.ClientId), SecretRedactor.Hint(pending.ClientCode));
            return Results.Redirect(redirectUri.ToString());
        } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) {
            logger.LogWarning("HaloPSA didn't answer during sign-in | error={Error}", ex.GetType().Name);
            return LoginPages.Failed(
                context,
                "HaloPSA didn't answer. Check that it's reachable, then try signing in again.",
                StatusCodes.Status502BadGateway);
        } catch (Exception ex) {
            logger.LogError(ex, "OAuth callback token exchange error");
            return LoginPages.Failed(context, "Something went wrong while signing in. Try again.", StatusCodes.Status500InternalServerError);
        }
    }

    internal sealed class CallbackMarker { }
}
