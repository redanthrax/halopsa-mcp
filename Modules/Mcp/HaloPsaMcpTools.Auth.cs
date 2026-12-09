using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Services;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private static string ExplainStatus(int status) => status switch {
        >= 200 and < 300 => "ok",
        400 => "bad request (often = scope present but tenant feature/SQL gate refused; or 'Please contact the administrator')",
        401 => "unauthenticated",
        403 => "forbidden (scope not granted to this OAuth app)",
        404 => "endpoint not found (tenant feature off?)",
        408 => "timeout",
        0   => "network error",
        _   => $"http {status}"
    };

    [McpServerTool]
    [Description("Desktop stdio setup helper. Returns whether .env and OAuth are configured, if a HaloPSA session exists, the login URL, and next steps for the user. Call this when the user is installing or troubleshooting local MCP setup.")]
    public static async Task<string> HalopsaSetup(
        AppConfig appConfig, ITokenStore tokenStore, CancellationToken cancellationToken = default) {
        var authenticated = await tokenStore.HasValidTokensAsync(cancellationToken).ConfigureAwait(false);
        var status = DesktopSetupEvaluator.Evaluate(appConfig, authenticated);
        return JsonSerializer.Serialize(new {
            mode = status.Mode,
            ready_for_tools = status.ReadyForTools,
            authenticated = status.Authenticated,
            login_url = status.LoginUrl,
            next_step = status.NextStep,
            checks = status.Checks.Select(c => new { id = c.Id, ok = c.Ok, detail = c.Detail }),
            desktop_setup_hint = status.DesktopSetupHint
        }, IndentedJsonOptions);
    }

    [McpServerTool]
    [Description("Returns the public login URL for this HaloPSA MCP server instance. This is the URL users click in their browser to authenticate. The URL is server-specific (differs between local dev, staging, and production); call this rather than recalling a URL from a previous session.")]
    public static string HalopsaGetLoginUrl(AppConfig appConfig) {
        var url = HaloPsaMcpConstants.GetLoginUrl(appConfig);
        return JsonSerializer.Serialize(new {
            login_url = url,
        }, IndentedJsonOptions);
    }

    [McpServerTool]
    [Description(HaloPsaMcpConstants.HalopsaAuthStatusDescription)]
    public static async Task<string> HalopsaAuthStatus(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return HaloPsaMcpConstants.AuthErrorMessage(appConfig);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        try {
            var result = await client.GetAsync<JsonElement>("/api/Agent/me", null, cts.Token).ConfigureAwait(false);
            var name = result.TryGetProperty("name", out var n) ? n.GetString() : HaloPsaMcpConstants.UnknownAgentName;
            var email = result.TryGetProperty("email", out var e) ? e.GetString() : "";
            return JsonSerializer.Serialize(new {
                authenticated = true,
                agent_name = name,
                agent_email = email,
                message = HaloPsaMcpConstants.AuthenticatedMessage,
                login_url = HaloPsaMcpConstants.GetLoginUrl(appConfig),
                cache_webhook = await CacheWebhookStatusAsync(client, appConfig, cts.Token).ConfigureAwait(false)
            }, IndentedJsonOptions);
        } catch (TaskCanceledException) {
            return JsonSerializer.Serialize(new {
                authenticated = false,
                error = HaloPsaMcpConstants.AuthTimeoutError,
                login_url = HaloPsaMcpConstants.GetLoginUrl(appConfig)
            }, IndentedJsonOptions);
        } catch (HttpRequestException ex) {
            return JsonSerializer.Serialize(new {
                authenticated = false,
                error = string.Format(CultureInfo.InvariantCulture, HaloPsaMcpConstants.AuthNetworkErrorFormat, ex.Message),
                login_url = HaloPsaMcpConstants.GetLoginUrl(appConfig)
            }, IndentedJsonOptions);
        } catch (Exception ex) {
            return JsonSerializer.Serialize(new {
                authenticated = false,
                error = string.Format(CultureInfo.InvariantCulture, HaloPsaMcpConstants.AuthFailedFormat, ex.Message),
                login_url = HaloPsaMcpConstants.GetLoginUrl(appConfig)
            }, IndentedJsonOptions);
        }
    }

    private static async Task<object?> CacheWebhookStatusAsync(HaloPsaClient client, AppConfig appConfig, CancellationToken cancellationToken) {
        if (McpRuntime.HostMode != McpHostMode.Http) {
            return null;
        }
        try {
            return CacheWebhookSetup.Describe(await CacheWebhookSetup.CheckAsync(client, appConfig, cancellationToken).ConfigureAwait(false));
        } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) {
            return new { state = "unknown", message = "Couldn't check the cache webhook: " + ex.Message };
        }
    }

    [McpServerTool(Name = CacheWebhookSetup.SetupToolName)]
    [Description("Check, create or repair the HaloPSA webhook that evicts this server's read cache when data changes in HaloPSA. " +
                 "Without confirm it only previews what it would create or change. With confirm=true it applies it. " +
                 "Needs the admin:webhooks permission on the server's HaloPSA API application and an agent allowed to manage webhooks; " +
                 "if either is missing it says so instead.")]
    public static async Task<string> HalopsaSetupCacheWebhook(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Apply the change. Omit or false to preview only.")] bool confirm = false,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }
        return JsonSerializer.Serialize(
            await CacheWebhookSetup.SetupAsync(client, appConfig, confirm, cancellationToken).ConfigureAwait(false), IndentedJsonOptions);
    }

    [McpServerTool(Name = HaloPsaCacheObservation.ClearCacheToolName)]
    [Description("Clear this session's cached HaloPSA reads so the next calls fetch fresh data. Use when a result says it was served from cache and you need current values.")]
    public static async Task<string> HalopsaClearCache(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }
        var cleared = await client.ClearSessionCacheAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new {
            success = cleared,
            message = cleared
                ? "Cached reads for this session were cleared. Repeat the request to fetch fresh data."
                : "The cache could not be cleared. Results marked as cached expire on their own within their TTL."
        }, IndentedJsonOptions);
    }

    [McpServerTool]
    [Description("Decode the current HaloPSA access token and return granted scopes/permissions and identity claims (agent_id, role, etc). Use this right after authenticating to verify what the MCP server is allowed to do on your behalf.")]
    public static async Task<string> HalopsaWhoami(
        AppConfig appConfig,
        IHttpContextAccessor? httpContextAccessor,
        ITokenStore? tokenStorage,
        CancellationToken cancellationToken = default) {
        string? haloAccess = null;
        long? expiresAt = null;

        var ctx = httpContextAccessor?.HttpContext;
        if (ctx != null) {
            var authHeader = ctx.Request.Headers.Authorization.ToString();
            if (!string.IsNullOrEmpty(authHeader) &&
                authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) {
                var mcpToken = authHeader.Substring(7);
                var entry = tokenStorage is null ? null
                    : await tokenStorage.GetTokenAsync(mcpToken, cancellationToken).ConfigureAwait(false);
                if (entry != null) {
                    haloAccess = entry.AccessToken;
                    expiresAt = entry.ExpiresAt;
                }
            }
        }
        if (haloAccess == null) {
            var entry = tokenStorage is null ? null
                : await tokenStorage.GetDefaultTokenAsync(cancellationToken).ConfigureAwait(false);
            if (entry != null) {
                haloAccess = entry.AccessToken;
                expiresAt = entry.ExpiresAt;
            }
        }

        if (string.IsNullOrEmpty(haloAccess)) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }

        var claims = JwtClaimsReader.TryReadClaims(haloAccess);
        if (claims == null) {
            return JsonSerializer.Serialize(new {
                authenticated = true,
                jwt = false,
                message = "Access token is not a JWT (opaque token) — HaloPSA does not expose claims for this token.",
                expires_at_unix_ms = expiresAt
            }, IndentedJsonOptions);
        }

        var scopes = JwtClaimsReader.ExtractScopes(claims);
        string? agentId = claims.TryGetValue("agent_id", out var aid) ? aid.ToString() : null;
        string? userId = claims.TryGetValue("sub", out var sub) ? sub.GetString() : null;
        string? clientId = claims.TryGetValue("client_id", out var cid) ? cid.GetString() : null;
        string? role = claims.TryGetValue("role", out var r) ? r.ToString() : null;
        long? exp = claims.TryGetValue("exp", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt64() : null;

        var sortedClaims = JwtClaimsReader.Render(claims, IndentedJsonOptions);

        return JsonSerializer.Serialize(new {
            authenticated = true,
            jwt = true,
            agent_id = agentId,
            user_id = userId,
            client_id = clientId,
            role,
            scopes,
            expires_at_unix = exp,
            expires_at_session_unix_ms = expiresAt,
            all_claims = JsonElement.Parse(sortedClaims)
        }, IndentedJsonOptions);
    }

    [McpServerTool]
    [Description("Probe HaloPSA endpoints to discover which permissions/scopes the current access token actually has. Returns a per-capability allow/deny map (200=allowed, 401=auth, 403=forbidden, 404=not found, 408=timeout). Use when the JWT is opaque and scopes can't be read from claims, or to verify what the user can do before attempting work.")]
    public static async Task<string> HalopsaCapabilities(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken = default) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }

        var probes = new (string Label, string Endpoint)[] {
            ("read:agents",      "/api/Agent"),
            ("read:clients",     "/api/Client"),
            ("read:tickets",     "/api/Tickets"),
            ("read:contracts",   "/api/ClientContract"),
            ("read:assets",      "/api/Asset"),
            ("read:invoices",    "/api/Invoice"),
            ("read:reporting",   "/api/Report"),
            ("read:knowledge",   "/api/KBArticle"),
            ("read:status",      "/api/Status"),
            ("read:users",       "/api/Users"),
            ("read:sites",       "/api/Site"),
            ("read:teams",       "/api/Team"),
        };

        var readResults = await Task.WhenAll(probes.Select(async p => {
            var status = await client.ProbeAsync(p.Endpoint, cancellationToken).ConfigureAwait(false);
            return new {
                capability = p.Label,
                endpoint = p.Endpoint,
                method = "GET",
                status,
                allowed = status >= 200 && status < 300,
                reason = ExplainStatus(status)
            };
        })).ConfigureAwait(false);

        var editReportingStatus = await client.ProbePostAsync(
            "/api/Report",
            new object[] { new { _loadreportonly = true, sql = "SELECT 1 WHERE 1=0" } },
            cancellationToken).ConfigureAwait(false);

        var writeResults = new[] {
            new {
                capability = "edit:reporting",
                endpoint = "/api/Report",
                method = "POST",
                status = editReportingStatus,
                allowed = editReportingStatus >= 200 && editReportingStatus < 300,
                reason = ExplainStatus(editReportingStatus)
            }
        };

        var results = readResults.Concat(writeResults).ToArray();

        var allowed = results.Where(r => r.allowed).Select(r => r.capability).ToArray();
        var denied  = results.Where(r => !r.allowed && (r.status == 403 || r.status == 400)).Select(r => r.capability).ToArray();

        return JsonSerializer.Serialize(new {
            summary = new {
                allowed_count = allowed.Length,
                denied_count = denied.Length,
                allowed,
                denied,
                hint = denied.Length > 0
                    ? "Forbidden capabilities are missing from the OAuth app's permission grants in HaloPSA. Edit the application in HaloPSA admin → Configuration → Integrations → HaloPSA API → Applications, enable the missing scopes, then re-authenticate at " + HaloPsaMcpConstants.GetLoginUrl(appConfig)
                    : "All probed capabilities are accessible."
            },
            probes = results
        }, IndentedJsonOptions);
    }
}
