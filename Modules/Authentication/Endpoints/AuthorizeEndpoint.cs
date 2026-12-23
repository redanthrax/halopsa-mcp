using System.Globalization;
using System.Security.Cryptography;
using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace HaloPsaMcp.Modules.Authentication.Endpoints;

/// <summary>
/// OAuth 2.1 authorization endpoint.
/// Requires client_id (DCR-issued) and exact-match redirect_uri.
/// </summary>
internal static class AuthorizeEndpoint {
    public static void MapAuthorize(this IEndpointRouteBuilder app) {
        app.MapGet("/authorize", Authorize)
            .RequireRateLimiting("oauth");
        app.MapPost("/authorize", Decide)
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(MaxDecisionBytes))
            .RequireRateLimiting("oauth");
    }

    private const int MaxStateChars = 4_096;
    private const int MaxChallengeChars = 128;
    private const int MaxDecisionBytes = 4 * 1024;

    private static IResult Authorize(
        AppConfig config,
        HaloPsaConfig haloPsaConfig,
        ClientRegistrationStore clientStore,
        IOAuthFlowStore flowStore,
        ILogger<AuthorizeMarker> logger,
        HttpContext context,
        [FromQuery] string? client_id,
        [FromQuery] string? redirect_uri,
        [FromQuery] string? code_challenge,
        [FromQuery] string? code_challenge_method,
        [FromQuery] string? state,
        [FromQuery] string? resource) {
        if (string.IsNullOrEmpty(client_id) ||
            string.IsNullOrEmpty(redirect_uri) ||
            string.IsNullOrEmpty(code_challenge)) {
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "Missing client_id, redirect_uri or code_challenge"
            });
        }

        if (code_challenge.Length > MaxChallengeChars || state?.Length > MaxStateChars) {
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "state or code_challenge is too long"
            });
        }

        if (!OAuthResourceValidation.IsValid(config, resource)) {
            logger.LogWarning("Authorize rejected — invalid resource | resource={Resource}",
                LogValue.Clean(resource));
            return Results.BadRequest(new {
                error = "invalid_target",
                error_description = "Requested resource is not supported by this authorization server"
            });
        }

        // Enforce S256 explicitly. RFC 7636: default is "plain" which we must reject.
        var method = code_challenge_method ?? "plain";
        if (!string.Equals(method, "S256", StringComparison.Ordinal)) {
            logger.LogWarning("Authorize rejected — non-S256 challenge method | method={Method} client={ClientId}",
                LogValue.Clean(method), SecretRedactor.Hint(client_id));
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "code_challenge_method must be S256"
            });
        }

        if (!Uri.TryCreate(redirect_uri, UriKind.Absolute, out var parsedRedirect) ||
            (parsedRedirect.Scheme != "https" && parsedRedirect.Scheme != "http")) {
            return Results.BadRequest(new {
                error = "invalid_request", error_description = "redirect_uri must be a valid absolute URL"
            });
        }
        // Allow http only for loopback (RFC 8252)
        if (parsedRedirect.Scheme == "http" && !parsedRedirect.IsLoopback) {
            return Results.BadRequest(new {
                error = "invalid_request", error_description = "redirect_uri must be HTTPS (http allowed only for loopback)"
            });
        }

        var registered = clientStore.Get(client_id);
        if (registered is null) {
            logger.LogWarning("Authorize rejected — unknown client | client={ClientId}",
                SecretRedactor.Hint(client_id));
            return Results.BadRequest(new {
                error = "invalid_client", error_description = "Unknown client_id — register first via /register"
            });
        }

        if (!clientStore.ValidateRedirectUri(client_id, redirect_uri)) {
            logger.LogWarning("Authorize rejected — redirect_uri mismatch | client={ClientId}",
                SecretRedactor.Hint(client_id));
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "redirect_uri does not match a registered URI"
            });
        }

        var allowlist = DcrRedirectUriAllowlist.Resolve();
        if (allowlist.Enabled && !allowlist.Allows(redirect_uri)) {
            logger.LogWarning("Authorize rejected — redirect_uri not in MCP_DCR_ALLOWED_REDIRECT_URIS | client={ClientId}",
                SecretRedactor.Hint(client_id));
            return Results.BadRequest(new {
                error = "invalid_request",
                error_description = "redirect_uri is not allowed by MCP_DCR_ALLOWED_REDIRECT_URIS policy"
            });
        }

        var clientCode = Convert.ToHexString(RandomNumberGenerator.GetBytes(16))
            .ToLower(CultureInfo.InvariantCulture);
        var haloPsaVerifier = PkceHelper.GenerateCodeVerifier();
        var request = Convert.ToHexString(RandomNumberGenerator.GetBytes(16))
            .ToLower(CultureInfo.InvariantCulture);
        var clientRedirect = RedirectUriNormalizer.Normalize(redirect_uri);

        flowStore.AddPending(request, new PendingAuth {
            HaloPsaVerifier = haloPsaVerifier,
            ClientRedirectUri = clientRedirect,
            BrowserHash = SignInBrowserCookie.Issue(context, config),
            ClientState = state,
            ClientCodeChallenge = code_challenge,
            ClientCode = clientCode,
            ClientId = client_id,
            Resource = OAuthResourceValidation.BindResource(config, resource),
            Expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10 * 60 * 1000
        });

        return ConsentPage.Ask(context, registered.ClientName, clientRedirect, haloPsaConfig.Url, request);
    }

    private static IResult Decide(
        AppConfig config,
        HaloPsaConfig haloPsaConfig,
        IOAuthFlowStore flowStore,
        ILogger<AuthorizeMarker> logger,
        HttpContext context,
        [FromForm] string? request,
        [FromForm] string? decision) {
        if (string.IsNullOrEmpty(request)
            || !flowStore.TryRemovePending(request, out var pending)
            || pending is not { IsDirectLogin: false, Approved: false }
            || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > pending.Expires
            || !SignInBrowserCookie.Matches(context, config, pending.BrowserHash)) {
            logger.LogWarning("Sign-in approval rejected — request unknown, expired or from another browser | request={RequestHint}",
                SecretRedactor.Hint(request));
            return ConsentPage.Failed(context);
        }

        if (!string.Equals(decision, "continue", StringComparison.Ordinal)) {
            var refused = QueryHelpers.AddQueryString(pending.ClientRedirectUri, "error", "access_denied");
            return Results.Redirect(string.IsNullOrEmpty(pending.ClientState)
                ? refused
                : QueryHelpers.AddQueryString(refused, "state", pending.ClientState));
        }

        var oauthState = Convert.ToHexString(RandomNumberGenerator.GetBytes(16))
            .ToLower(CultureInfo.InvariantCulture);
        flowStore.AddPending(oauthState, pending with { Approved = true });

        var haloPsaAuthUrl = PkceHelper.BuildAuthUrl(
            haloPsaConfig.Url,
            haloPsaConfig.ClientId,
            haloPsaConfig.GetTenant(),
            AppConfigRuntime.OAuthCallbackUrl(config),
            oauthState,
            PkceHelper.GenerateCodeChallenge(pending.HaloPsaVerifier));

        logger.LogInformation("Authorize OK | client={ClientId} state={StateHint}",
            SecretRedactor.Hint(pending.ClientId), SecretRedactor.Hint(oauthState));
        return Results.Redirect(haloPsaAuthUrl);
    }

    /// <summary>Marker class for ILogger&lt;T&gt; categorization.</summary>
    internal sealed class AuthorizeMarker { }
}
