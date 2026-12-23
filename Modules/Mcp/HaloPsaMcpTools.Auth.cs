using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    internal static readonly (string Label, string Endpoint)[] PermissionProbes = [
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
        ("read:sales",       "/api/Opportunities"),
        ("read:quotes",      "/api/Quotation"),
        ("read:projects",    "/api/Projects"),
        ("read:timesheets",  "/api/TimesheetEvent"),
        ("read:feedback",    "/api/Feedback"),
        ("read:appointments", "/api/Appointment"),
        ("read:salesorders", "/api/SalesOrder"),
        ("read:recurringinvoices", "/api/RecurringInvoice"),
        ("read:items",       "/api/Item"),
        ("read:suppliers",   "/api/Supplier"),
        ("read:purchaseorders", "/api/PurchaseOrder"),
    ];

    private static string ExplainStatus(int status) => status switch {
        >= 200 and < 300 => "ok",
        400 => "bad request (often = scope present but tenant feature/SQL gate refused; or 'Please contact the administrator')",
        401 => "unauthenticated",
        403 => "forbidden (the agent's role or the API application's permissions don't allow it)",
        404 => "endpoint not found (tenant feature off?)",
        408 => "timeout",
        0   => "network error",
        _   => $"http {status}"
    };

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Desktop stdio setup helper. Returns whether settings and OAuth are configured, if a HaloPSA session exists, the login URL, and next steps for the user. Call this when the user is installing or troubleshooting local MCP setup.")]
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

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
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

    [McpServerTool(Name = CacheWebhookSetup.SetupToolName, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Check, create or repair the HaloPSA webhook that evicts this server's read cache when data changes in HaloPSA " +
                 "and fills the event inbox (halopsa_events_list). " +
                 "It previews what it would create or change, then asks the user to apply it when the client can; otherwise the " +
                 "preview returns a confirmation_token: show it to the user, then repeat the call with confirm=true and the token. " +
                 "Needs the admin:webhooks permission on the server's HaloPSA API application and an agent allowed to manage webhooks; " +
                 "if either is missing it says so instead.")]
    public static async Task<string> HalopsaSetupCacheWebhook(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        ApiPolicy policy,
        ApiConfirmationTokens confirmationTokens,
        [Description("true to apply with confirmation_token; omit or false to preview only")] bool confirm = false,
        [Description("Token from a previous preview, when the client can't ask the user")] string? confirmation_token = null,
        McpServer? server = null,
        CancellationToken cancellationToken = default) {
        if (confirm && policy.Options.ReadOnly) {
            throw new ToolInputException($"the server is read-only ({ApiPolicyOptions.ReadOnlyEnv}=true), so the webhook can only be previewed.");
        }
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }
        var preview = await CacheWebhookSetup.SetupAsync(client, appConfig, confirm: false, cancellationToken).ConfigureAwait(false);
        var previewJson = JsonSerializer.Serialize(preview, IndentedJsonOptions);
        if (policy.Options.ReadOnly || !TryDescribeWebhookAction(previewJson, out var promptMessage)) {
            return previewJson;
        }
        if (McpInteractions.CanAsk(server)) {
            var outcome = await McpInteractions.TryConfirmAsync(server, promptMessage, cancellationToken).ConfigureAwait(false);
            if (outcome == ElicitationOutcome.Confirmed) {
                return await ApplyWebhookAsync(client, appConfig, cancellationToken).ConfigureAwait(false);
            }
            return WithWebhookMessage(previewJson, outcome == ElicitationOutcome.Declined
                ? "The user declined. Nothing was changed."
                : "Nothing was changed. The confirmation prompt couldn't be shown to the user; try again.");
        }
        if (policy.Options.RequireHumanConfirmation) {
            return confirm ? WithWebhookMessage(previewJson, NoHumanConfirmation) : previewJson;
        }

        var bound = JsonNode.Parse(previewJson)!.AsObject();
        bound.Remove("message");
        var binding = ApiConfirmationBinding.For("POST", "/api/Webhook", bound, client.SessionId);
        var decision = await new TokenApiWriteConfirmer(confirmationTokens)
            .ConfirmAsync(binding, confirm, confirmation_token, cancellationToken).ConfigureAwait(false);
        switch (decision.State) {
            case ApiConfirmationState.Approved:
                return await ApplyWebhookAsync(client, appConfig, cancellationToken).ConfigureAwait(false);
            case ApiConfirmationState.Rejected:
                throw new ToolInputException(decision.Reason ?? "confirmation rejected");
        }
        var pending = JsonNode.Parse(previewJson)!.AsObject();
        pending["message"] = "Preview only; nothing was changed. Show it to the user; if they approve, call " + CacheWebhookSetup.SetupToolName +
                             " again with confirm=true and this confirmation_token. The token works once, for this change and session only.";
        pending["confirmation_token"] = decision.Token;
        pending["expires_at"] = decision.ExpiresAt?.ToString("O", CultureInfo.InvariantCulture);
        return pending.ToJsonString(IndentedJsonOptions);
    }

    private static async Task<string> ApplyWebhookAsync(HaloPsaClient client, AppConfig appConfig, CancellationToken cancellationToken) {
        var applied = await CacheWebhookSetup.SetupAsync(client, appConfig, confirm: true, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(applied, IndentedJsonOptions);
    }

    private static string WithWebhookMessage(string previewJson, string message) {
        var root = JsonNode.Parse(previewJson)!.AsObject();
        root["message"] = message;
        return root.ToJsonString(IndentedJsonOptions);
    }

    private static bool TryDescribeWebhookAction(string previewJson, out string message) {
        message = "";
        using var doc = JsonDocument.Parse(previewJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("action", out var actionEl)
            || actionEl.ValueKind != JsonValueKind.String
            || actionEl.GetString() is not ("create" or "update") and var _) {
            return false;
        }
        var action = actionEl.GetString()!;
        var target = root.TryGetProperty("webhook", out var wh) && wh.ValueKind == JsonValueKind.Object
            && wh.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
            ? urlEl.GetString()
            : "this server";
        message = $"Apply HaloPSA cache webhook {action} targeting {target}?";
        return true;
    }

    [McpServerTool(Name = HaloPsaCacheObservation.ClearCacheToolName, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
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

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Show who the server acts as and what it may do: the access token's identity claims and granted scopes. " +
                 "With probe_permissions=true it also tries read endpoints (and the reporting SQL gate) and reports allow/deny per capability, " +
                 "for opaque tokens whose scopes can't be read.")]
    public static async Task<string> HalopsaWhoami(
        AppConfig appConfig,
        IHttpContextAccessor? httpContextAccessor,
        ITokenStore? tokenStorage,
        HaloPsaClientFactory clientFactory,
        [Description("Also probe HaloPSA endpoints to see which permissions the token really has")] bool probe_permissions = false,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) {
        var identity = await TokenIdentityAsync(appConfig, httpContextAccessor, tokenStorage, cancellationToken).ConfigureAwait(false);
        if (!probe_permissions || identity is null) {
            return identity ?? HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }
        var probes = await ProbePermissionsAsync(clientFactory, httpContextAccessor, appConfig, progress, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new {
            identity = JsonElement.Parse(identity),
            permissions = JsonElement.Parse(probes)
        }, IndentedJsonOptions);
    }

    private static async Task<string?> TokenIdentityAsync(
        AppConfig appConfig,
        IHttpContextAccessor? httpContextAccessor,
        ITokenStore? tokenStorage,
        CancellationToken cancellationToken) {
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
            return null;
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

    private static async Task<string> ProbePermissionsAsync(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken) {
        var client = await clientFactory.CreateClientAsync(GetContext(httpContextAccessor), cancellationToken).ConfigureAwait(false);
        if (client == null) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        }

        var totalSteps = PermissionProbes.Length + 1;
        var completed = 0;
        McpInteractions.ReportProgress(progress, 0, totalSteps, "Probing HaloPSA endpoint permissions...");

        var readResults = await Task.WhenAll(PermissionProbes.Select(async p => {
            var status = await client.ProbeAsync(p.Endpoint, cancellationToken).ConfigureAwait(false);
            var done = Interlocked.Increment(ref completed);
            McpInteractions.ReportProgress(progress, done, totalSteps, $"Probed {p.Label}");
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
        McpInteractions.ReportProgress(progress, totalSteps, totalSteps, "Finished probing HaloPSA permissions");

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
                    ? "Denied capabilities are blocked by the signed-in agent's role or missing from the API application's permissions in HaloPSA. Check the agent's role, or edit the application in HaloPSA admin → Configuration → Integrations → HaloPSA API → Applications, enable the missing scopes, then re-authenticate at " + HaloPsaMcpConstants.GetLoginUrl(appConfig)
                    : "All probed capabilities are accessible."
            },
            probes = results
        }, IndentedJsonOptions);
    }
}
