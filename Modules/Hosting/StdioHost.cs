using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.Mcp;
using JasperFx;
using Serilog;

namespace HaloPsaMcp.Modules.Hosting;

/// <summary>Desktop host: MCP over stdio, with a local OAuth listener for sign-in.</summary>
internal static class StdioHost {
    public static async Task<int> RunAsync(string[] args, AppConfig appConfig, DateTime startedAt, string logFormat) {
        Directory.CreateDirectory("logs");
        UnixFilePermissions.TrySetDirectoryUserOnly("logs");

        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddUserSecretsAndEnvironment(args);

        builder.UseHaloPsaMcpSerilog(logFormat, McpHostMode.DesktopStdio);
        builder.AddHaloPsaMcpCore(appConfig, McpHostMode.DesktopStdio)
            .WithStdioServerTransport();
        builder.Services.AddHostedService<DesktopLoginBootstrapService>();

        var actualHttpPort = HostingSetup.ProbePort(appConfig.HttpPort);
        if (actualHttpPort != appConfig.HttpPort) {
            AppConfigRuntime.EffectivePublicBaseUrl = $"http://localhost:{actualHttpPort}";
            AppConfigRuntime.PortFallbackActive = true;
            Log.Warning(
                "Port {Port} is in use; OAuth server bound to {Fallback}. Login URL updated for this session — free port {Port} and restart to use AUTH_BASE_URL again.",
                appConfig.HttpPort, AppConfigRuntime.EffectivePublicBaseUrl, appConfig.HttpPort);
        }

        builder.WebHost.ConfigureKestrel(options => {
            if (HttpStartupGuards.StdioOAuthBindAllInterfaces()) {
                options.ListenAnyIP(actualHttpPort);
            } else {
                options.ListenLocalhost(actualHttpPort);
            }
        });

        var app = builder.Build();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        // DNS rebinding lets a web page reach this listener under its own host name.
        app.Use((context, next) => StdioHostFilter.InvokeAsync(context, next, appConfig));
        app.MapHaloPsaMcpCommon(startedAt, McpHostMode.DesktopStdio);

        var loginUrl = HaloPsaMcpConstants.GetLoginUrl(appConfig);
        Log.Information("HaloPSA MCP ready (desktop stdio)");
        Log.Information("Sign in: {LoginUrl}", loginUrl);
        Log.Information("Status page: {BaseUrl}/", AppConfigRuntime.ResolvePublicBaseUrl(appConfig));

        // Only "codegen" goes through JasperFx: its default command would write to stdout and break stdio MCP.
        if (args is ["codegen", ..]) {
            return await app.RunJasperFxCommands(args).ConfigureAwait(false);
        }

        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }
}
