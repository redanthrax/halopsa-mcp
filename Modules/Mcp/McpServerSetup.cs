using System.Diagnostics;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Common.Security;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using HaloPsaMcp.Modules.Common;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.Mcp;

internal static class McpServerSetup {
    internal static IServiceCollection AddMcpSessionInstructions(this IServiceCollection services) {
        services.AddSingleton<IConfigureOptions<McpServerOptions>, McpServerInstructionsConfigurer>();
        services.AddSingleton<IConfigureOptions<McpServerOptions>, McpToolAllowlistConfigurer>();
        return services;
    }

    internal static IMcpServerBuilder AddMcpToolPolicies(this IMcpServerBuilder builder) =>
        builder.WithRequestFilters(filters => {
            filters.AddCallToolFilter(ToolAuditFilter);
        });

    internal static void ConfigureHttpSessionInstructions(HttpServerTransportOptions options) {
        options.ConfigureSessionOptions = async (context, mcpOptions, cancellationToken) => {
            var config = context.RequestServices.GetRequiredService<AppConfig>();
            var tokenStore = context.RequestServices.GetRequiredService<ITokenStore>();
            mcpOptions.ServerInstructions = await McpSessionInstructions
                .BuildForHttpSessionAsync(context, config, tokenStore, cancellationToken).ConfigureAwait(false);
        };
    }

    private static McpRequestFilter<CallToolRequestParams, CallToolResult> ToolAuditFilter =>
        next => async (context, cancellationToken) => {
            var request = context.Params!;
            var tool = request.Name ?? "unknown";
            if (!McpToolAllowlist.IsAllowed(tool)) {
                return new CallToolResult {
                    IsError = true,
                    Content = [new TextContentBlock { Text = $"Tool '{tool}' is not enabled on this deployment." }]
                };
            }

            var services = context.Services ?? context.Server.Services
                ?? throw new InvalidOperationException("MCP tool call has no service provider.");
            var logger = services.GetRequiredService<ILogger<ToolAuditMarker>>();
            var tokenStore = services.GetRequiredService<ITokenStore>();
            var httpAccessor = services.GetService<IHttpContextAccessor>();
            var user = ToolAuditHelper.ResolveUserHint(httpAccessor?.HttpContext, tokenStore);
            var argsHash = ToolAuditHelper.HashArgs(request.Arguments);
            var traceId = Activity.Current?.TraceId.ToString() ?? "none";
            var started = DateTimeOffset.UtcNow;

            try {
                using var cacheObservation = HaloPsaCacheObservation.Begin();
                var result = await next(context, cancellationToken).ConfigureAwait(false);
                HaloPsaCacheObservation.AppendNotice(result, cacheObservation.OldestHit, DateTimeOffset.UtcNow);
                var status = result.IsError == true ? "error" : "ok";
                logger.ToolAudit(user, tool, argsHash, started, traceId, status);
                Activity.Current?.SetTag("mcp.tool", tool);
                Activity.Current?.SetTag("mcp.tool.args_hash", argsHash);
                Activity.Current?.SetTag("mcp.tool.status", status);
                Activity.Current?.SetTag("mcp.user", user);
                return result;
            } catch (HaloPsaApiException ex) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "error");
                Activity.Current?.SetTag("mcp.tool.status", "error");
                return new CallToolResult {
                    IsError = true,
                    Content = [new TextContentBlock { Text = $"HaloPSA error: {ex.Message}" }]
                };
            } catch (ToolInputException ex) {
                logger.ToolAudit(user, tool, argsHash, started, traceId, "rejected");
                Activity.Current?.SetTag("mcp.tool.status", "rejected");
                return new CallToolResult {
                    IsError = true,
                    Content = [new TextContentBlock { Text = $"Invalid request: {ex.Message}" }]
                };
            } catch (Exception ex) {
                logger.ToolAuditFailed(ex, user, tool, argsHash, started, traceId, "exception");
                Activity.Current?.SetTag("mcp.tool.status", "exception");
                throw;
            }
        };

    private sealed class McpServerInstructionsConfigurer(
        AppConfig config,
        ITokenStore tokenStore) : IConfigureOptions<McpServerOptions> {
        public void Configure(McpServerOptions options) {
            // IConfigureOptions is synchronous and runs once at stdio startup.
            var authenticated = tokenStore.HasValidTokensAsync().GetAwaiter().GetResult();
            options.ServerInstructions = McpSessionInstructions.Build(config, authenticated, McpRuntime.HostMode);
        }
    }

    private sealed class McpToolAllowlistConfigurer(HaloPsaCacheOptions cacheOptions) : IConfigureOptions<McpServerOptions> {
        public void Configure(McpServerOptions options) {
            McpToolAllowlist.FilterToolCollection(options);
            if (!cacheOptions.IsEnabled && options.ToolCollection is { } tools) {
                foreach (var tool in tools.Where(t => t.ProtocolTool.Name == HaloPsaCacheObservation.ClearCacheToolName).ToList()) {
                    tools.Remove(tool);
                }
            }
        }
    }

    private sealed class ToolAuditMarker { }
}
