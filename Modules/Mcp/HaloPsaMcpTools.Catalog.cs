using System.ComponentModel;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Agents;
using HaloPsaMcp.Modules.HaloPsa.Queries.Assets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Clients;
using HaloPsaMcp.Modules.HaloPsa.Queries.Contracts;
using HaloPsaMcp.Modules.HaloPsa.Queries.KnowledgeBase;
using HaloPsaMcp.Modules.HaloPsa.Queries.Projects;
using HaloPsaMcp.Modules.HaloPsa.Queries.Reports;
using HaloPsaMcp.Modules.HaloPsa.Queries.Sites;
using HaloPsaMcp.Modules.HaloPsa.Queries.Users;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Wolverine;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private static readonly string[] ClientSummaryFields = [
        "id", "name", "inactive", "toplevel_id", "toplevel_name", "main_site_id", "website", "phonenumber", "accountmanagertech"
    ];

    private static readonly string[] UserSummaryFields = [
        "id", "name", "firstname", "surname", "emailaddress", "phonenumber", "mobilenumber", "client_id", "client_name",
        "site_id", "site_name", "inactive", "isserviceaccount", "jobtitle"
    ];

    private static readonly string[] AssetSummaryFields = [
        "id", "inventory_number", "key_field", "key_field2", "key_field3", "assettype_id", "assettype_name",
        "client_id", "client_name", "site_id", "site_name", "username", "status_id", "inactive"
    ];

    private static readonly string[] FeedbackFields = [
        "id", "ticket_id", "score", "score_band", "date", "comment", "user_message", "is_survey", "customsurveyfields", "fields"
    ];

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List client contracts (/api/ClientContract) with budget and usage hours, to spot overages. Filter by client or search text.")]
    public static Task<string> HalopsaListContracts(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most contracts to return (1-500, default 25)")] int limit = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListContractsResult>(
            bus, appConfig,
            new ListContractsQuery(limit,
                client_id is > 0 ? client_id : null,
                string.IsNullOrEmpty(search) ? null : search),
            r => RenderRows("contracts", r, null), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA clients (customers). Filter with search. Use halopsa_query for counts or aggregation.")]
    public static Task<string> HalopsaListClients(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most clients to return (1-500, default 25)")] int limit = 25,
        [Description("Search text")] string? search = null,
        [Description("Include inactive clients")] bool include_inactive = false,
        CancellationToken cancellationToken = default) =>
        Invoke<ListClientsResult>(
            bus, appConfig,
            new ListClientsQuery(limit, string.IsNullOrEmpty(search) ? null : search, include_inactive),
            r => RenderRows("clients", r, ClientSummaryFields), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a single HaloPSA client by ID.")]
    public static Task<string> HalopsaGetClient(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Client ID")] int id,
        CancellationToken cancellationToken = default) =>
        Invoke<GetClientResult>(bus, appConfig, new GetClientQuery(id), r => RenderData(r.Data), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List a client's sites.")]
    public static Task<string> HalopsaListSites(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Client ID")] int client_id,
        [Description("Most sites to return (1-500, default 25)")] int limit = 25,
        CancellationToken cancellationToken = default) =>
        Invoke<ListSitesResult>(
            bus, appConfig,
            new ListSitesQuery(client_id, limit),
            r => RenderRows("sites", r, null), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA agents (technicians). Filter with search.")]
    public static Task<string> HalopsaListAgents(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most agents to return (1-500, default 25)")] int limit = 25,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListAgentsResult>(
            bus, appConfig,
            new ListAgentsQuery(limit, string.IsNullOrEmpty(search) ? null : search),
            r => RenderRows("agents", r, null), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA end users (customer contacts). Filter by client, site or search text; rows of other clients or sites are dropped.")]
    public static Task<string> HalopsaListUsers(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most users to return (1-500, default 25)")] int limit = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Site ID")] int? site_id = null,
        [Description("Search text (name or email)")] string? search = null,
        [Description("Include inactive users")] bool include_inactive = false,
        CancellationToken cancellationToken = default) =>
        Invoke<ListUsersResult>(
            bus, appConfig,
            new ListUsersQuery(limit, client_id, string.IsNullOrEmpty(search) ? null : search, site_id, include_inactive),
            r => RenderRows("users", r, UserSummaryFields), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA assets (devices). Filter by client, site, user or search text. HaloPSA ignores a user filter on assets, " +
                 "so for user_id each asset's users are checked (at most 50 assets).")]
    public static Task<string> HalopsaListAssets(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most assets to return (1-500, default 25)")] int limit = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Site ID")] int? site_id = null,
        [Description("End user ID whose assets to list")] int? user_id = null,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListAssetsResult>(
            bus, appConfig,
            new ListAssetsQuery(limit, client_id, string.IsNullOrEmpty(search) ? null : search, site_id, user_id),
            r => RenderRows("assets", r, AssetSummaryFields), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a single HaloPSA asset by ID.")]
    public static Task<string> HalopsaGetAsset(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Asset ID")] int id,
        CancellationToken cancellationToken = default) =>
        Invoke<GetAssetResult>(bus, appConfig, new GetAssetQuery(id), r => RenderData(r.Data), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA knowledge base articles. Filter with search. Article text is cut to a short excerpt; halopsa_get_kb_article returns it in full.")]
    public static Task<string> HalopsaListKbArticles(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most articles to return (1-500, default 25)")] int limit = 25,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListKbArticlesResult>(
            bus, appConfig,
            new ListKbArticlesQuery(limit, string.IsNullOrEmpty(search) ? null : search),
            r => RenderRows("articles", r, null, excerpt: ListExcerpt.KbArticleBodies), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a single HaloPSA knowledge base article by ID.")]
    public static Task<string> HalopsaGetKbArticle(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Article ID")] int id,
        CancellationToken cancellationToken = default) =>
        InvokeJson<GetKbArticleQuery, GetKbArticleResult>(bus, appConfig, new GetKbArticleQuery(id), r => r.Data, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA report definitions registered in the tenant. Filter with search.")]
    public static Task<string> HalopsaListReports(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most reports to return (1-500, default 25)")] int limit = 25,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListReportsResult>(
            bus, appConfig,
            new ListReportsQuery(limit, string.IsNullOrEmpty(search) ? null : search),
            r => RenderRows("reports", r, null, excerpt: ListExcerpt.ReportSql), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a HaloPSA report definition (parameters, SQL, layout) by ID.")]
    public static Task<string> HalopsaGetReportDefinition(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Report ID")] int id,
        CancellationToken cancellationToken = default) =>
        InvokeJson<GetReportDefinitionQuery, GetReportDefinitionResult>(
            bus, appConfig, new GetReportDefinitionQuery(id), r => r.Data, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Run a saved HaloPSA report by ID and return its rows. start_date and end_date set the reporting period of reports " +
                 "that filter on a date (halopsa_get_report_definition shows reportingperiod and reportingperioddatefield); " +
                 "for ad hoc SQL use halopsa_query.")]
    public static async Task<string> HalopsaRunReport(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Report ID (halopsa_list_reports)")] int id,
        [Description("Most rows to return (1-500, default 100)")] int limit = 100,
        [Description("Reporting period start, ISO 8601 (sent as reportingperiodstartdate)")] string? start_date = null,
        [Description("Reporting period end, ISO 8601 (sent as reportingperiodenddate)")] string? end_date = null,
        [Description("HaloPSA reporting period code, as in the report definition's reportingperiod; omit for the report's own")] int? reporting_period = null,
        [Description("Client ID, for reports that filter by client")] int? client_id = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) {
        McpInteractions.ReportProgress(progress, 0, 1, $"Running HaloPSA report #{id}...");
        var output = await Invoke<RunReportResult>(
            bus, appConfig,
            new RunReportQuery(id, Math.Clamp(limit, 1, HaloPsaPaging.MaxLimit), start_date, end_date, reporting_period, client_id is > 0 ? client_id : null),
            r => RenderRows("rows", r, null, new JsonObject { ["report_id"] = id, ["name"] = r.Name }), cancellationToken).ConfigureAwait(false);
        McpInteractions.ReportProgress(progress, 1, 1, $"Finished HaloPSA report #{id}");
        return output;
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List customer satisfaction feedback (survey responses: score, comment, date, ticket), newest first, optionally for one ticket.")]
    public static Task<string> HalopsaListSurveys(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most responses to return (1-500, default 25)")] int limit = 25,
        [Description("Ticket ID")] int? ticket_id = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListSurveysResult>(
            bus, appConfig,
            new ListSurveysQuery(Math.Clamp(limit, 1, HaloPsaPaging.MaxLimit), ticket_id is > 0 ? ticket_id : null),
            r => RenderRows("feedback", r, FeedbackFields), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA projects (request types with RTIsProject = 1) from the reporting database, so project tasks aren't mixed in. " +
                 "Filters: client, summary text, open_only.")]
    public static Task<string> HalopsaListProjects(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most projects to return (1-500, default 25)")] int limit = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Case-insensitive text in the project summary")] string? search = null,
        [Description("Exclude cancelled (8) and closed (9) projects (default true)")] bool open_only = true,
        CancellationToken cancellationToken = default) =>
        Invoke<ListProjectsResult>(
            bus, appConfig,
            new ListProjectsQuery(limit,
                client_id is > 0 ? client_id : null,
                string.IsNullOrEmpty(search) ? null : search,
                open_only),
            r => RenderRows("projects", r, null,
                new JsonObject { ["source"] = "FAULTS via REQUESTTYPE.RTIsProject = 1", ["open_only"] = open_only }), cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA sales opportunities. Filter by client or search text. details is cut to a short excerpt.")]
    public static Task<string> HalopsaListOpportunities(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Most opportunities to return (1-500, default 25)")] int limit = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        Invoke<ListOpportunitiesResult>(
            bus, appConfig,
            new ListOpportunitiesQuery(limit,
                client_id is > 0 ? client_id : null,
                string.IsNullOrEmpty(search) ? null : search),
            r => RenderRows("opportunities", r, null, excerpt: ListExcerpt.OpportunityDetails), cancellationToken);
}
