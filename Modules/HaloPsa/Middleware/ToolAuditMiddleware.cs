using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Security;
using Wolverine;
using HaloPsaMcp.Modules.Common;

namespace HaloPsaMcp.Modules.HaloPsa.Middleware;

/// <summary>
/// Wolverine middleware that supplements MCP-level tool_audit with handler-level records.
/// </summary>
[SuppressMessage("Performance", "CA1515", Justification = "Wolverine rejects non-public middleware types.")]
public static class ToolAuditMiddleware {
    public static async Task BeforeAsync(
        Envelope envelope,
        IHttpContextAccessor? httpAccessor,
        ITokenStore tokenStore,
        ILogger logger,
        CancellationToken cancellationToken) {
        if (logger.IsEnabled(LogLevel.Debug)) {
            logger.HandlerAuditStart(
                ToolAuditHelper.ResolveUserHint(httpAccessor?.HttpContext, tokenStore),
                envelope.Message?.GetType().Name ?? envelope.MessageType ?? "unknown",
                DateTimeOffset.UtcNow,
                Activity.Current?.TraceId.ToString() ?? "none");
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public static void After(
        Envelope envelope,
        IHttpContextAccessor? httpAccessor,
        ITokenStore tokenStore,
        ILogger logger) {
        logger.HandlerAuditOk(
            ToolAuditHelper.ResolveUserHint(httpAccessor?.HttpContext, tokenStore),
            envelope.Message?.GetType().Name ?? envelope.MessageType ?? "unknown",
            DateTimeOffset.UtcNow,
            Activity.Current?.TraceId.ToString() ?? "none");
    }
}
