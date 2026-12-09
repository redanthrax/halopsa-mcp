using System.ComponentModel;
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

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List client contracts (/api/ClientContract) with budget and usage hours, to spot overages. Filter by client or search text.")]
    public static Task<string> HalopsaListContracts(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Max contracts to return (default 25, max 100)")] int count = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        InvokeJson<ListContractsQuery, ListContractsResult>(
            bus, appConfig,
            new ListContractsQuery(Math.Clamp(count, 1, 100),
                client_id is > 0 ? client_id : null,
                string.IsNullOrEmpty(search) ? null : search),
            r => r.Data, cancellationToken);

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
        [Description("Max sites to return (1-100)")] int count = 25,
        CancellationToken cancellationToken = default) =>
        InvokeJson<ListSitesQuery, ListSitesResult>(
            bus, appConfig,
            new ListSitesQuery(client_id, Math.Clamp(count, 1, 100)),
            r => r.Data, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA agents (technicians). Filter with search.")]
    public static Task<string> HalopsaListAgents(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Max agents to return (1-100)")] int count = 25,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        InvokeJson<ListAgentsQuery, ListAgentsResult>(
            bus, appConfig,
            new ListAgentsQuery(Math.Clamp(count, 1, 100), string.IsNullOrEmpty(search) ? null : search),
            r => r.Data, cancellationToken);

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
    [Description("List HaloPSA knowledge base articles. Filter with search.")]
    public static Task<string> HalopsaListKbArticles(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Max articles to return (1-100)")] int count = 25,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        InvokeJson<ListKbArticlesQuery, ListKbArticlesResult>(
            bus, appConfig,
            new ListKbArticlesQuery(Math.Clamp(count, 1, 100), string.IsNullOrEmpty(search) ? null : search),
            r => r.Data, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get a single HaloPSA knowledge base article by ID.")]
    public static Task<string> HalopsaGetKbArticle(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Article ID")] int id,
        CancellationToken cancellationToken = default) =>
        InvokeJson<GetKbArticleQuery, GetKbArticleResult>(bus, appConfig, new GetKbArticleQuery(id), r => r.Data, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA report definitions registered in the tenant.")]
    public static Task<string> HalopsaListReports(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Max reports to return (1-100)")] int count = 25,
        CancellationToken cancellationToken = default) =>
        InvokeJson<ListReportsQuery, ListReportsResult>(
            bus, appConfig,
            new ListReportsQuery(Math.Clamp(count, 1, 100)),
            r => r.Data, cancellationToken);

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
    [Description("Run a saved HaloPSA report by ID and return its rows. parameters is an optional JSON object passed to the report.")]
    public static Task<string> HalopsaRunReport(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Report ID")] int id,
        [Description("Optional JSON object of report parameters, e.g. {\"start\":\"2026-01-01\"}")] string? parameters = null,
        CancellationToken cancellationToken = default) =>
        InvokeJson<RunReportQuery, RunReportResult>(
            bus, appConfig,
            new RunReportQuery(id, string.IsNullOrEmpty(parameters) ? null : parameters),
            r => r.Data, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List satisfaction survey responses, optionally for one ticket.")]
    public static Task<string> HalopsaListSurveys(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Max survey responses to return (1-100)")] int count = 25,
        [Description("Ticket ID")] int? ticket_id = null,
        CancellationToken cancellationToken = default) =>
        InvokeJson<ListSurveysQuery, ListSurveysResult>(
            bus, appConfig,
            new ListSurveysQuery(Math.Clamp(count, 1, 100), ticket_id is > 0 ? ticket_id : null),
            r => r.Data, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA projects (request types with RTIsProject = 1) from the reporting database, so project tasks aren't mixed in. " +
                 "Filters: client, summary text, open_only.")]
    public static Task<string> HalopsaListProjects(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Max projects to return (1-100)")] int count = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Case-insensitive text in the project summary")] string? search = null,
        [Description("Exclude cancelled (8) and closed (9) projects (default true)")] bool open_only = true,
        CancellationToken cancellationToken = default) =>
        InvokeJson<ListProjectsQuery, ListProjectsResult>(
            bus, appConfig,
            new ListProjectsQuery(Math.Clamp(count, 1, 100),
                client_id is > 0 ? client_id : null,
                string.IsNullOrEmpty(search) ? null : search,
                open_only),
            r => r.Data, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List HaloPSA sales opportunities. Filter by client or search text.")]
    public static Task<string> HalopsaListOpportunities(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("Max opportunities to return (1-100)")] int count = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        InvokeJson<ListOpportunitiesQuery, ListOpportunitiesResult>(
            bus, appConfig,
            new ListOpportunitiesQuery(Math.Clamp(count, 1, 100),
                client_id is > 0 ? client_id : null,
                string.IsNullOrEmpty(search) ? null : search),
            r => r.Data, cancellationToken);
}
