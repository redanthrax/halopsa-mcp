using System.Threading.RateLimiting;
using HaloPsaMcp.Modules.Authentication.Endpoints;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Metrics;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Pages;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Json;
using Wolverine;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;

namespace HaloPsaMcp.Modules.Hosting;

internal static class HostingSetup {
    internal const int OAuthPermitsPerIp = 600;

    public static void UseHaloPsaMcpSerilog(this WebApplicationBuilder builder, string logFormat, McpHostMode mode) {
        builder.Host.UseSerilog((context, config) => {
            config
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning);
            if (mode == McpHostMode.Http) {
                config
                    .MinimumLevel.Override("HaloPsaMcp.Modules.Authentication", LogEventLevel.Debug)
                    .MinimumLevel.Override("HaloPsaMcp.Modules.HaloPsa", LogEventLevel.Debug)
                    .MinimumLevel.Override("HaloPsaMcp.Modules.Common", LogEventLevel.Debug);
            }
            config.Enrich.FromLogContext();

            // Stdio mode: stdout carries MCP JSON-RPC, so every log goes to stderr.
            var stderrFrom = mode == McpHostMode.DesktopStdio ? LogEventLevel.Verbose : (LogEventLevel?)null;
            if (logFormat == "json") {
                config.WriteTo.Console(new JsonFormatter(renderMessage: true), standardErrorFromLevel: stderrFrom);
            } else {
                config.WriteTo.Console(standardErrorFromLevel: stderrFrom, formatProvider: System.Globalization.CultureInfo.InvariantCulture);
            }
            if (mode == McpHostMode.DesktopStdio) {
                config.WriteTo.File("logs/mcp.log", rollingInterval: RollingInterval.Day, formatProvider: System.Globalization.CultureInfo.InvariantCulture);
            }
        });
    }

    /// <summary>
    /// Registers everything both host modes share and returns the MCP server builder
    /// for the caller to add its transport.
    /// </summary>
    public static IMcpServerBuilder AddHaloPsaMcpCore(this WebApplicationBuilder builder, AppConfig appConfig, McpHostMode mode) {
        McpRuntime.HostMode = mode;
        builder.Services.AddSingleton(appConfig);
        builder.Services.AddAllModules(builder.Configuration);
        builder.Services.AddHttpClient();

        // Give in-flight requests a chance to drain when k8s/docker sends SIGTERM.
        builder.Services.Configure<HostOptions>(o => {
            o.ShutdownTimeout = TimeSpan.FromSeconds(30);
        });

        // Rate limiting on OAuth endpoints — defends /authorize, /token, /register
        // against brute-force PKCE / DCR-flooding attacks. Partition by DCR-issued
        // client_id when present so multiple legitimate users behind a shared NAT
        // (corporate egress IP) don't share a bucket; fall back to IP for /register
        // where no client_id exists yet.
        builder.Services.AddRateLimiter(options => {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("oauth", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    ResolveOAuthPartitionKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions {
                        PermitLimit = 60,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 5,
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                    }));
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
                httpContext.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName == "oauth"
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon",
                        _ => new FixedWindowRateLimiterOptions {
                            PermitLimit = OAuthPermitsPerIp,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        })
                    : RateLimitPartition.GetNoLimiter(""));
            if (mode == McpHostMode.Http) {
                options.AddPolicy("register", httpContext =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon",
                        _ => new FixedWindowRateLimiterOptions {
                            PermitLimit = 20,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        }));
                options.AddPolicy(HaloPsaWebhookEndpoint.RateLimitPolicy, httpContext =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon",
                        _ => new FixedWindowRateLimiterOptions {
                            PermitLimit = 300,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                        }));
            }
        });

        // Wolverine handler discovery — IMessageBus routes MCP tool invocations
        // to the static Handle methods in Modules/HaloPsa/Handlers.
        builder.Host.UseWolverine(WolverineConfiguration.Configure);

        builder.Services.AddMcpSessionInstructions();
        return builder.Services.AddMcpServer()
            .WithTools<HaloPsaMcpTools>()
            .WithPrompts<HaloPsaMcpPrompts>()
            .WithResources<HaloPsaMcpResources>()
            .WithCompleteHandler(McpCompletions.HandleAsync)
            .WithSubscribeToResourcesHandler(McpResourceSubscriptionRegistry.HandleSubscribeAsync)
            .WithUnsubscribeFromResourcesHandler(McpResourceSubscriptionRegistry.HandleUnsubscribeAsync)
            .AddMcpToolPolicies();
    }

    /// <summary>Rate limiting plus the health, metrics and OAuth endpoints both modes serve.</summary>
    public static void MapHaloPsaMcpCommon(this WebApplication app, DateTime startedAt, McpHostMode mode) {
        app.Use(ReadTokenFormAsync);
        app.UseRateLimiter();
        MapHealthEndpoints(app, startedAt);
        app.MapMetrics(startedAt);
        app.MapPageAssets();
        app.MapOAuthEndpoints(desktop: mode == McpHostMode.DesktopStdio);
    }

    private static void MapHealthEndpoints(WebApplication app, DateTime startedAt) {
        // Liveness — process is alive. K8s restarts on failure; should only fail
        // when the process is genuinely wedged. Always 200 once Kestrel is up.
        app.MapGet("/health", () => Results.Ok(new {
            status = "alive",
            uptime_seconds = (long)(DateTime.UtcNow - startedAt).TotalSeconds
        }));

        // Readiness — should this pod receive traffic? Returns 503 + a minimal body
        // when a critical dependency is missing. Public probe endpoint: do NOT
        // include session counts, schema dump timestamps, or any other detail that
        // would aid reconnaissance. Set MCP_READY_VERBOSE=1 in trusted environments
        // to expose detailed checks.
        app.MapGet("/ready", async (SchemaCatalogService schema, ITokenStore tokens, ApiCatalogService apiCatalog) => {
            var verbose = string.Equals(
                AppSettings.Get("MCP_READY_VERBOSE"), "1", StringComparison.Ordinal);
            var tokenStoreHealthy = await tokens.CheckHealthAsync().ConfigureAwait(false);
            var ready = tokenStoreHealthy;
            var status = ready
                ? (schema.IsLoaded ? "ready" : "degraded")
                : "not_ready";

            if (!verbose) {
                return Results.Json(new { status }, statusCode: ready ? 200 : 503);
            }
            return Results.Json(new {
                status,
                uptime_seconds = (long)(DateTime.UtcNow - startedAt).TotalSeconds,
                checks = new {
                    schema_catalog = new {
                        healthy = schema.IsLoaded,
                        table_count = schema.TableCount,
                        dumped_at = schema.DumpedAt
                    },
                    api_catalog = ApiCatalogStatusView(apiCatalog.Status),
                    token_storage = new {
                        healthy = tokenStoreHealthy,
                        backend = tokens.Backend,
                        session_count = await tokens.GetSessionCountAsync().ConfigureAwait(false),
                        active_sessions = await tokens.GetActiveSessionCountAsync().ConfigureAwait(false)
                    }
                }
            }, statusCode: ready ? 200 : 503);
        });
    }

    private static object ApiCatalogStatusView(ApiCatalogStatus status) => new {
        state = status.State,
        operation_count = status.Operations,
        source = status.Source,
        cache = status.CacheBackend,
        spec_hash = status.SpecHash,
        api_version = status.ApiVersion,
        fetched_at = status.FetchedAt,
        loaded_at = status.LoadedAt,
        last_error = status.LastError
    };

    internal static int ProbePort(int preferred) {
        try {
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, preferred);
            probe.Start();
            probe.Stop();
            return preferred;
        } catch (System.Net.Sockets.SocketException) {
            using var fallback = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            fallback.Start();
            var port = ((System.Net.IPEndPoint)fallback.LocalEndpoint).Port;
            fallback.Stop();
            return port;
        }
    }

    // The rate limiter partitions synchronously, so the form has to be read before it runs.
    private static async Task ReadTokenFormAsync(HttpContext ctx, RequestDelegate next) {
        if (ctx.Request.Path.StartsWithSegments("/token") && ctx.Request.HasFormContentType) {
            try {
                await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
            } catch (BadHttpRequestException ex) {
                ctx.Response.StatusCode = ex.StatusCode;
                return;
            } catch (InvalidDataException) {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
        }
        await next(ctx).ConfigureAwait(false);
    }

    // Always keyed by client IP: client_id and bearer values are caller-chosen. A registered client_id
    // splits a shared egress IP (such as the Claude connector backend) into per-client buckets.
    internal static string ResolveOAuthPartitionKey(HttpContext ctx) {
        var ip = "ip:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "anon");
        string? clientId = ctx.Request.Query["client_id"];
        if (string.IsNullOrEmpty(clientId)) {
            clientId = ctx.Features.Get<IFormFeature>()?.Form?["client_id"];
        }
        return !string.IsNullOrEmpty(clientId) &&
               ctx.RequestServices.GetService<ClientRegistrationStore>()?.Contains(clientId) == true
            ? ip + "|cid:" + clientId
            : ip;
    }
}
