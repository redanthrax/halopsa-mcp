using System.Collections.Concurrent;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.HaloPsa.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>Leaves tools out of a user's list when HaloPSA refuses that user the area they work on.</summary>
internal sealed partial class McpToolAccess(
    HaloPsaClientFactory clientFactory, ITokenStore tokenStore, ILogger<McpToolAccess> logger, TimeProvider? timeProvider = null) {
    internal const string SqlProbe = "POST /api/Report";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    internal static readonly TimeSpan IncompleteLifetime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    internal static readonly IReadOnlyDictionary<string, string[]> ToolsByProbe = new Dictionary<string, string[]>(StringComparer.Ordinal) {
        ["/api/Tickets"] = ["halopsa_list_tickets", "halopsa_get_ticket", "halopsa_list_actions", "halopsa_ticket_summary",
            "halopsa_list_ticket_approvals", "halopsa_list_attachments", "halopsa_download_attachment", "halopsa_create_ticket",
            "halopsa_update_ticket", "halopsa_add_action", "halopsa_upload_attachment", "halopsa_link_tickets"],
        ["/api/Client"] = ["halopsa_list_clients", "halopsa_get_client", "halopsa_create_client", "halopsa_update_client"],
        ["/api/Site"] = ["halopsa_list_sites", "halopsa_get_site", "halopsa_create_site", "halopsa_update_site"],
        ["/api/Users"] = ["halopsa_list_users", "halopsa_create_user", "halopsa_update_user"],
        ["/api/Agent"] = ["halopsa_list_agents"],
        ["/api/ClientContract"] = ["halopsa_list_contracts", "halopsa_get_contract"],
        ["/api/Asset"] = ["halopsa_list_assets", "halopsa_get_asset", "halopsa_create_asset", "halopsa_update_asset"],
        ["/api/Timesheet"] = ["halopsa_get_timesheet", "halopsa_create_timesheet", "halopsa_update_timesheet"],
        ["/api/TimesheetEvent"] = ["halopsa_list_timesheet_events", "halopsa_upsert_timesheet_event", "halopsa_delete_timesheet_event"],
        ["/api/Appointment"] = ["halopsa_list_appointments", "halopsa_create_appointment", "halopsa_update_appointment",
            "halopsa_delete_appointment"],
        ["/api/KBArticle"] = ["halopsa_list_kb_articles", "halopsa_get_kb_article", "halopsa_create_kb_article", "halopsa_update_kb_article"],
        ["/api/Report"] = ["halopsa_list_reports", "halopsa_get_report_definition", "halopsa_run_report"],
        [SqlProbe] = ["halopsa_query", "halopsa_get_contract_utilisation", "halopsa_list_projects"],
        ["/api/Feedback"] = ["halopsa_list_surveys"],
        ["/api/Opportunities"] = ["halopsa_list_opportunities"],
        ["/api/Quotation"] = ["halopsa_list_quotes", "halopsa_get_quote", "halopsa_create_quote", "halopsa_update_quote"],
        ["/api/SalesOrder"] = ["halopsa_list_sales_orders", "halopsa_get_sales_order"],
        ["/api/Invoice"] = ["halopsa_list_invoices", "halopsa_get_invoice"],
        ["/api/RecurringInvoice"] = ["halopsa_list_recurring_invoices", "halopsa_get_recurring_invoice"],
        ["/api/Item"] = ["halopsa_list_items", "halopsa_get_item"],
        ["/api/Supplier"] = ["halopsa_list_suppliers", "halopsa_get_supplier"],
        ["/api/PurchaseOrder"] = ["halopsa_list_purchase_orders", "halopsa_get_purchase_order"]
    };

    private static readonly Dictionary<string, string> ProbeByTool = ToolsByProbe
        .SelectMany(p => p.Value, (p, tool) => (tool, p.Key)).ToDictionary(p => p.tool, p => p.Key, StringComparer.Ordinal);

    private sealed record Access(HashSet<string> Refused, DateTimeOffset ExpiresAt);
    private sealed record Listed(string? SessionId);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Access> _bySession = new(StringComparer.Ordinal);
    private Listed? _desktopList;

    internal async Task ApplyAsync(ListToolsResult result, HttpContext? context, CancellationToken cancellationToken) {
        result.CacheScope = CacheScope.Private;
        var client = await clientFactory.CreateClientAsync(context, cancellationToken).ConfigureAwait(false);
        if (context is null) {
            Volatile.Write(ref _desktopList, new Listed(client?.SessionId));
        }
        if (client is null) {
            return;
        }
        var probes = result.Tools.Select(t => ProbeByTool.GetValueOrDefault(t.Name)).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var refused = await RefusedAsync(client, probes, cancellationToken).ConfigureAwait(false);
        result.Tools = [.. result.Tools.Where(t => !ProbeByTool.TryGetValue(t.Name, out var probe) || !refused.Contains(probe))];
    }

    /// <summary>Tells a desktop client to list again when someone signed in after it last did.</summary>
    internal async Task NotifyIfDesktopSessionChangedAsync(McpServer server, CancellationToken cancellationToken) {
        if (Volatile.Read(ref _desktopList) is not { } listed) {
            return;
        }
        try {
            var session = await tokenStore.GetDefaultTokenAsync(cancellationToken).ConfigureAwait(false);
            if (session is null || string.Equals(session.SessionId, listed.SessionId, StringComparison.Ordinal)
                || Interlocked.CompareExchange(ref _desktopList, new Listed(session.SessionId), listed) != listed) {
                return;
            }
            await server.SendNotificationAsync(NotificationMethods.ToolListChangedNotification, cancellationToken).ConfigureAwait(false);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            LogNotifyFailed(logger, ex);
        }
    }

    private async Task<HashSet<string>> RefusedAsync(HaloPsaClient client, HashSet<string> probes, CancellationToken cancellationToken) {
        var now = _time.GetUtcNow();
        if (client.SessionId is { } known && _bySession.TryGetValue(known, out var cached) && cached.ExpiresAt > now) {
            return cached.Refused;
        }
        var statuses = await Task.WhenAll(probes.Select(async probe => (Probe: probe, Status: probe == SqlProbe
            ? await client.ProbeSqlAsync(ProbeTimeout, cancellationToken).ConfigureAwait(false)
            : await client.ProbeAsync(probe, ProbeTimeout, cancellationToken).ConfigureAwait(false)))).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var refused = statuses.Where(s => s.Status == StatusCodes.Status403Forbidden).Select(s => s.Probe).ToHashSet(StringComparer.Ordinal);
        var incomplete = statuses.Any(s => s.Status is 0 or 401 or 408 or 429 or >= 500);
        if (client.SessionId is { } session) {
            foreach (var expired in _bySession.Where(e => e.Value.ExpiresAt <= now)) {
                _bySession.TryRemove(expired);
            }
            _bySession[session] = new Access(refused, now + (incomplete ? IncompleteLifetime : Lifetime));
        }
        LogChecked(logger, refused.Count, statuses.Length, string.Join(", ", refused.Order(StringComparer.Ordinal)));
        return refused;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "HaloPSA refused {Refused} of {Total} areas to this user; their tools are hidden: {Areas}")]
    private static partial void LogChecked(ILogger logger, int refused, int total, string areas);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not tell the client that its tool list changed")]
    private static partial void LogNotifyFailed(ILogger logger, Exception exception);
}
