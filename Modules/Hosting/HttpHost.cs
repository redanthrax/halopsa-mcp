using HaloPsaMcp.Modules.Authentication.Middleware;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Middleware;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Workflow;
using Serilog;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;

namespace HaloPsaMcp.Modules.Hosting;

/// <summary>Streamable HTTP host for multi-user deployments (Docker, Kubernetes).</summary>
internal static class HttpHost {
    public static async Task<int> RunAsync(string[] args, AppConfig appConfig, DateTime startedAt, string logFormat) {
        var app = Build(args, appConfig, startedAt, logFormat);

        Log.Information("HaloPSA MCP server running on http://localhost:{Port}", appConfig.HttpPort);
        Log.Information("MCP HTTP transport | sessionMode={SessionMode}", McpHttpTransportConfiguration.ResolveSessionMode());
        Log.Information("OAuth login: http://localhost:{Port}/login", appConfig.HttpPort);
        Log.Information("MCP endpoint: http://localhost:{Port}/mcp", appConfig.HttpPort);
        if (WorkflowOptions.ApiKeyWithoutOptIn) {
            Log.Information("A workflow model API key is set but {EnabledEnv} isn't true, so the workflow worker is off",
                WorkflowOptions.EnabledEnv);
        }

        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }

    internal static WebApplication Build(
        string[] args, AppConfig appConfig, DateTime startedAt, string logFormat,
        Action<WebApplicationBuilder>? configure = null) {
        HttpStartupGuards.EnsureHttpModeSecurity();
        HttpStartupGuards.EnsureUrlsUseTls(
            ("HALOPSA_URL", appConfig.HaloPsa.Url),
            ("AUTH_BASE_URL", appConfig.AuthBaseUrl),
            ("HALOPSA_PUBLIC_URL", appConfig.PublicBaseUrl));
        DataProtectionKeyRing.EnsureProtectedForServer();

        var builder = WebApplication.CreateBuilder(args);

        // HTTP/AKS mode: never silently fall back to "default" session for handlers
        // that lack an HttpContext. Each request must carry its own bearer.
        TokenStoreRuntime.DisableDefaultFallback = true;

        builder.UseHaloPsaMcpSerilog(logFormat, McpHostMode.Http);
        builder.AddHaloPsaMcpCore(appConfig, McpHostMode.Http)
            .WithHttpTransport(McpHttpTransportConfiguration.Configure);

        // Trust X-Forwarded-* only from TRUSTED_PROXY_CIDRS (loopback by default).
        TrustedProxyConfiguration.Configure(builder.Services);
        builder.Services.AddHsts(o => {
            o.Preload = true;
            o.IncludeSubDomains = true;
            o.MaxAge = TimeSpan.FromDays(180);
        });
        builder.Services.AddMcpCors();
        builder.WebHost.ConfigureKestrel(options => {
            options.ListenAnyIP(appConfig.HttpPort);
        });
        configure?.Invoke(builder);

        var app = builder.Build();

        app.UseForwardedHeaders();
        app.UseHsts();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseCors(McpCorsConfiguration.PolicyName);
        app.MapHaloPsaMcpCommon(startedAt, McpHostMode.Http);
        app.MapHaloPsaWebhook();

        app.UseWhen(
            ctx => ctx.Request.Path.StartsWithSegments("/mcp"),
            branch => {
                branch.UseMiddleware<RequestLoggingMiddleware>();
                branch.UseMiddleware<McpAuthenticationMiddleware>();
            });

        app.MapMcp("/mcp").DisableAntiforgery();
        return app;
    }
}
