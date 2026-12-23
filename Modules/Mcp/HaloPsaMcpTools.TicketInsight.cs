using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private const int SummaryMaxGroups = 5000;

    private static readonly string[] ApprovalFields = [
        "ticket_id", "seq", "type", "result", "name", "summary", "note", "approver_note", "agent_id", "user_id", "emailaddress",
        "approval_process_name", "requestor_name", "datetime", "dateapproved", "approval_inprogress"
    ];

    private static readonly string[] CannedTextFields = ["id", "name", "group_name", "text", "html", "shortcut_key"];

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Open ticket workload in one call: totals, past their fix-by date, unassigned, not updated for stale_days, and the same counts by client, " +
                 "agent, team, priority and status, busiest first. Leaves out projects and opportunities. Use it instead of paging halopsa_list_tickets to count.")]
    public static Task<string> HalopsaTicketSummary(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Client ID")] int? client_id = null,
        [Description("Agent ID")] int? agent_id = null,
        [Description("Days without an update that count as stale (1-90, default 7)")] int stale_days = 7,
        [Description("Most entries in each breakdown (1-100, default 15)")] int top = 15,
        CancellationToken cancellationToken = default) {
        if (stale_days is < 1 or > 90) {
            throw new ToolInputException("stale_days must be 1-90");
        }
        top = Math.Clamp(top, 1, 100);
        var sql = TicketSummarySql(client_id, agent_id, stale_days);
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var result = await client.CachedAsync(HaloPsaCacheTier.List, "sql:ticket-summary", sql, [HaloPsaCacheTags.Tickets],
                ct => client.ExecuteQueryAsync(sql, ct), cancellationToken).ConfigureAwait(false);
            var groups = result.Rows.Select(r => JsonSerializer.SerializeToElement(r)).ToList();
            var summary = new JsonObject {
                ["scope"] = Scope(client_id, agent_id),
                ["stale_days"] = stale_days,
                ["totals"] = Counts(groups),
                ["by_client"] = Breakdown(groups, "client", top),
                ["by_agent"] = Breakdown(groups, "agent", top),
                ["by_team"] = Breakdown(groups, "team", top),
                ["by_priority"] = Breakdown(groups, "priority", top),
                ["by_status"] = Breakdown(groups, "status", top)
            };
            if (groups.Count >= SummaryMaxGroups) {
                summary["note"] = "Too many combinations to read them all, so the counts are partial: narrow with client_id or agent_id.";
            }
            return ToJson(summary);
        }, cancellationToken);
    }

    internal static string TicketSummarySql(int? clientId, int? agentId, int staleDays) {
        var filter = (clientId is > 0 ? string.Create(CultureInfo.InvariantCulture, $"AND f.Areaint = {clientId} ") : "")
            + (agentId is > 0 ? string.Create(CultureInfo.InvariantCulture, $"AND f.Assignedtoint = {agentId} ") : "");
        return string.Create(CultureInfo.InvariantCulture, $"""
            SELECT TOP {SummaryMaxGroups} a.aareadesc AS client, u.uname AS agent, f.sectio_ AS team, p.Pdesc AS priority, s.tstatusdesc AS status,
            COUNT(*) AS tickets,
            SUM(CASE WHEN f.fixbydate > '2000-01-01' AND f.fixbydate < GETUTCDATE() THEN 1 ELSE 0 END) AS overdue,
            SUM(CASE WHEN f.Assignedtoint IS NULL OR f.Assignedtoint IN (0, 1) THEN 1 ELSE 0 END) AS unassigned,
            SUM(CASE WHEN COALESCE(f.Flastactiondate, f.datecreated) < DATEADD(day, -{staleDays}, GETUTCDATE()) THEN 1 ELSE 0 END) AS stale
            FROM FAULTS f
            INNER JOIN REQUESTTYPE rt ON rt.RTid = f.RequestTypeNew AND rt.RTIsProject = 0 AND rt.RTIsOpportunity = 0
            LEFT JOIN AREA a ON a.Aarea = f.Areaint
            LEFT JOIN UNAME u ON u.Unum = f.Assignedtoint
            LEFT JOIN TSTATUS s ON s.Tstatus = f.Status
            LEFT JOIN POLICY p ON p.Pslaid = f.Slaid AND p.Ppolicy = f.seriousness
            WHERE f.FDeleted = 'False' AND f.Status NOT IN (8, 9) {filter}
            GROUP BY a.aareadesc, u.uname, f.sectio_, p.Pdesc, s.tstatusdesc
            ORDER BY COUNT(*) DESC
            """);
    }

    private static string Scope(int? clientId, int? agentId) {
        var parts = new[] {
            clientId is > 0 ? $"client {clientId}" : null,
            agentId is > 0 ? $"agent {agentId}" : null
        }.Where(p => p is not null).ToList();
        return parts.Count == 0 ? "all open tickets you can see" : string.Join(", ", parts);
    }

    private static JsonObject Counts(IReadOnlyCollection<JsonElement> groups) => new() {
        ["open"] = groups.Sum(g => HaloPsaJson.Int(g, "tickets") ?? 0),
        ["overdue"] = groups.Sum(g => HaloPsaJson.Int(g, "overdue") ?? 0),
        ["unassigned"] = groups.Sum(g => HaloPsaJson.Int(g, "unassigned") ?? 0),
        ["stale"] = groups.Sum(g => HaloPsaJson.Int(g, "stale") ?? 0)
    };

    private static JsonArray Breakdown(List<JsonElement> groups, string field, int top) =>
        new([.. groups
            .GroupBy(g => Blank(HaloPsaJson.String(g, field)) ?? "(none)", StringComparer.Ordinal)
            .Select(g => (Name: g.Key, Counts: Counts([.. g])))
            .OrderByDescending(g => g.Counts["open"]!.GetValue<int>())
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Take(top)
            .Select(g => {
                g.Counts.Insert(0, "name", g.Name);
                return (JsonNode)g.Counts;
            })]);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List ticket approvals (read-only): those of one ticket, or the ones waiting for you. HaloPSA emails people when an approval is answered " +
                 "or requested, so approve or reject in HaloPSA, or with halopsa_api_invoke after the user confirms.")]
    public static Task<string> HalopsaListTicketApprovals(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Ticket ID; omit for approvals waiting for the signed-in agent")] int? ticket_id = null,
        CancellationToken cancellationToken = default) {
        var parameters = ticket_id is > 0 ? Filters(("ticket_id", ticket_id)) : new() { ["mine"] = "true" };
        return WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var tags = ticket_id is > 0 and var id ? new[] { HaloPsaCacheTags.Ticket(id) } : [HaloPsaCacheTags.Tickets];
            var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.List, "/api/TicketApproval", parameters, tags, cancellationToken)
                .ConfigureAwait(false);
            var rows = new PagedRows(HaloPsaJson.Rows(data), false, null, 1).RecheckField("ticket_id", ticket_id is > 0 ? ticket_id : null);
            return RenderRows("approvals", new PagedListResult(rows.Rows, false, rows.DroppedByRecheck), ApprovalFields);
        }, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List the canned texts (saved reply templates) you can use, with their full text. Filter with search to find one to base a reply on.")]
    public static Task<string> HalopsaListCannedTexts(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Most canned texts to return (1-500, default 25)")] int limit = 25,
        [Description("Case-insensitive text in the name, group or body")] string? search = null,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var data = await client.GetCachedAsync<JsonElement>(
                HaloPsaCacheTier.Reference, "/api/CannedText", null, [HaloPsaCacheTags.Collection("CannedText")], cancellationToken).ConfigureAwait(false);
            var term = Blank(search);
            var matches = HaloPsaJson.Rows(data)
                .Where(t => term is null || new[] { "name", "group_name", "text", "html" }
                    .Any(f => HaloPsaJson.String(t, f)?.Contains(term, StringComparison.OrdinalIgnoreCase) == true))
                .ToList();
            var take = Math.Clamp(limit, 1, HaloPsaPaging.MaxLimit);
            return RenderRows("canned_texts", new PagedListResult([.. matches.Take(take)], matches.Count > take, 0), CannedTextFields);
        }, cancellationToken);
}
