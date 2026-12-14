using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Patterns;
using HaloPsaMcp.Modules.Triggers;
using HaloPsaMcp.Modules.Workflow;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>
/// Standard MCP resources and resource templates exposing HaloPSA schema docs, lookups,
/// records, event inbox and workflow proposals directly by URI, gated by <see cref="McpToolsets"/>.
/// </summary>
[McpServerResourceType]
internal sealed class HaloPsaMcpResources {
    internal const string SchemaReferenceUri = "halopsa://schema/reference";
    internal const string EventsInboxUri = "halopsa://events/inbox";
    internal const string WorkflowProposalsUri = "halopsa://workflow/proposals";
    internal const string TriggersRoutesUri = "halopsa://triggers/routes";
    internal const string PlaybooksCatalogUri = "halopsa://playbooks/catalog";
    internal const string SchemaErdTemplate = "halopsa://schema/erd/{domain}";
    internal const string LookupTemplate = "halopsa://lookups/{kind}";
    internal const string TicketTemplate = "halopsa://tickets/{id}";
    internal const string ClientTemplate = "halopsa://clients/{id}";
    internal const string AssetTemplate = "halopsa://assets/{id}";
    internal const string KbArticleTemplate = "halopsa://kb/{id}";

    internal const string SchemaReferenceName = "schema_reference";
    internal const string EventsInboxName = "events_inbox";
    internal const string WorkflowProposalsName = "workflow_proposals";
    internal const string TriggersRoutesName = "triggers_routes";
    internal const string PlaybooksCatalogName = "playbooks_catalog";
    internal const string SchemaErdName = "schema_erd";
    internal const string LookupName = "lookup";
    internal const string TicketName = "ticket";
    internal const string ClientName = "client";
    internal const string AssetName = "asset";
    internal const string KbArticleName = "kb_article";

    internal static readonly IReadOnlyDictionary<string, string> ResourceToolsets =
        new Dictionary<string, string>(StringComparer.Ordinal) {
            [SchemaReferenceName] = McpToolsets.Reporting,
            [SchemaErdName] = McpToolsets.Reporting,
            [EventsInboxName] = McpToolsets.Events,
            [WorkflowProposalsName] = McpToolsets.Workflow,
            [TriggersRoutesName] = McpToolsets.Triggers,
            [PlaybooksCatalogName] = McpToolsets.Playbooks,
            [LookupName] = McpToolsets.Tickets,
            [TicketName] = McpToolsets.Tickets,
            [ClientName] = McpToolsets.Crm,
            [AssetName] = McpToolsets.Assets,
            [KbArticleName] = McpToolsets.Kb
        };

    internal static bool IsNameAllowed(string? name, McpToolsets toolsets) =>
        name is not null
        && ResourceToolsets.TryGetValue(name, out var required)
        && toolsets.EnabledToolsets.Contains(required);

    internal static bool IsUriAllowed(string? uri, McpToolsets toolsets) =>
        RequiredToolsetForUri(uri) is { } required && toolsets.EnabledToolsets.Contains(required);

    internal static string? RequiredToolsetForUri(string? uri) {
        if (string.IsNullOrWhiteSpace(uri)) {
            return null;
        }
        return uri switch {
            SchemaReferenceUri => McpToolsets.Reporting,
            EventsInboxUri => McpToolsets.Events,
            WorkflowProposalsUri => McpToolsets.Workflow,
            TriggersRoutesUri => McpToolsets.Triggers,
            PlaybooksCatalogUri => McpToolsets.Playbooks,
            _ when uri.StartsWith("halopsa://schema/erd/", StringComparison.Ordinal) => McpToolsets.Reporting,
            _ when uri.StartsWith("halopsa://lookups/", StringComparison.Ordinal) => McpToolsets.Tickets,
            _ when uri.StartsWith("halopsa://tickets/", StringComparison.Ordinal) => McpToolsets.Tickets,
            _ when uri.StartsWith("halopsa://clients/", StringComparison.Ordinal) => McpToolsets.Crm,
            _ when uri.StartsWith("halopsa://assets/", StringComparison.Ordinal) => McpToolsets.Assets,
            _ when uri.StartsWith("halopsa://kb/", StringComparison.Ordinal) => McpToolsets.Kb,
            _ => null
        };
    }

    internal static string TicketUri(int id) => $"halopsa://tickets/{id.ToString(CultureInfo.InvariantCulture)}";
    internal static string ClientUri(int id) => $"halopsa://clients/{id.ToString(CultureInfo.InvariantCulture)}";
    internal static string AssetUri(int id) => $"halopsa://assets/{id.ToString(CultureInfo.InvariantCulture)}";

    [McpServerResource(UriTemplate = SchemaReferenceUri, Name = SchemaReferenceName, Title = "HaloPSA Reporting Schema Reference", MimeType = "text/markdown")]
    [Description("Canonical HaloPSA reporting database reference: key tables, joins, and domain notes.")]
    public static ResourceContents ReadSchemaReference() =>
        HaloPsaMcpTools.ReadSchemaReferenceText() is { } text
            ? Text(SchemaReferenceUri, "text/markdown", text)
            : throw new McpException("schema/reference.md not found beside the binary.");

    [McpServerResource(UriTemplate = EventsInboxUri, Name = EventsInboxName, Title = "HaloPSA Webhook Event Inbox", MimeType = "application/json")]
    [Description("Open HaloPSA webhook events (oldest first, ids only, no record content).")]
    public static async Task<ResourceContents> ReadEventsInbox(
        IEventInbox inbox,
        EventInboxOptions options,
        HaloPsaConfig config,
        CancellationToken cancellationToken) {
        var json = await HaloPsaMcpTools.HalopsaEventsList(inbox, options, config, limit: 50, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return Text(EventsInboxUri, "application/json", json);
    }

    [McpServerResource(UriTemplate = WorkflowProposalsUri, Name = WorkflowProposalsName, Title = "Pending Workflow Proposals", MimeType = "application/json")]
    [Description("Pending HaloPSA workflow proposals awaiting human approval.")]
    public static async Task<ResourceContents> ReadWorkflowProposals(
        WorkflowHub workflow,
        CancellationToken cancellationToken) {
        var json = await HaloPsaMcpTools.HalopsaWorkflowProposalsList(workflow, status: "pending", limit: 50, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return Text(WorkflowProposalsUri, "application/json", json);
    }

    [McpServerResource(UriTemplate = TriggersRoutesUri, Name = TriggersRoutesName, Title = "Outbound Event & Cron Triggers", MimeType = "application/json")]
    [Description("Configured outbound event and cron triggers from HALOPSA_TRIGGERS_FILE (secrets redacted).")]
    public static ResourceContents ReadTriggersRoutes(TriggerOptions options) {
        var json = HaloPsaMcpTools.HalopsaTriggersList(options);
        return Text(TriggersRoutesUri, "application/json", json);
    }

    [McpServerResource(UriTemplate = PlaybooksCatalogUri, Name = PlaybooksCatalogName, Title = "Ticket Playbooks Catalog", MimeType = "application/json")]
    [Description("Learned and customized Ticket Playbooks stored in PostgreSQL (recurring solutions, procedures, investigations, dispatch, scheduling, and custom kinds).")]
    public static async Task<ResourceContents> ReadPlaybooksCatalog(PatternHub playbooks, CancellationToken cancellationToken) {
        var json = await HaloPsaMcpTools.HalopsaPlaybooksList(playbooks, limit: 100, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Text(PlaybooksCatalogUri, "application/json", json);
    }

    [McpServerResource(UriTemplate = SchemaErdTemplate, Name = SchemaErdName, Title = "HaloPSA Domain ERD", MimeType = "text/markdown")]
    [Description("Mermaid ERD for a HaloPSA reporting database domain (tickets, crm, assets, billing, contracts, kb, projects, workflow, etc.).")]
    public static ResourceContents ReadSchemaErd(string domain) {
        var (resolved, text, error) = HaloPsaMcpTools.ReadSchemaErdText(domain);
        return text is not null
            ? Text($"halopsa://schema/erd/{resolved}", "text/markdown", text)
            : throw new McpException(error ?? "Unknown schema ERD domain.");
    }

    [McpServerResource(UriTemplate = LookupTemplate, Name = LookupName, Title = "HaloPSA Reference Lookup", MimeType = "application/json")]
    [Description("Reference lookup values by kind: status, ticket_type, outcome, category, priority, team, impact or urgency.")]
    public static async Task<ResourceContents> ReadLookup(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        string kind,
        CancellationToken cancellationToken) {
        var client = await RequireClientAsync(clientFactory, httpContextAccessor, appConfig, cancellationToken).ConfigureAwait(false);
        try {
            var json = await HaloPsaMcpTools.RenderLookupsAsync(client, kind, list: null, slaId: null, ticketTypeId: null, lookupId: null, cancellationToken)
                .ConfigureAwait(false);
            return Text($"halopsa://lookups/{kind.Trim().ToLowerInvariant()}", "application/json", json);
        } catch (ToolInputException ex) {
            throw new McpException(ex.Message);
        }
    }

    [McpServerResource(UriTemplate = TicketTemplate, Name = TicketName, Title = "HaloPSA Ticket", MimeType = "application/json")]
    [Description("Read a HaloPSA ticket by ID (trimmed detail fields, secret-like values redacted).")]
    public static Task<ResourceContents> ReadTicket(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        int id,
        CancellationToken cancellationToken) =>
        ReadEntityAsync(
            clientFactory, httpContextAccessor, appConfig,
            TicketUri(id),
            $"/api/Tickets/{Positive(id, "ticket id")}",
            [HaloPsaCacheTags.Ticket(id)],
            HaloPsaMcpConstants.TicketDetailFields,
            cancellationToken);

    [McpServerResource(UriTemplate = ClientTemplate, Name = ClientName, Title = "HaloPSA Client", MimeType = "application/json")]
    [Description("Read a HaloPSA client (customer) by ID with secret-like fields redacted.")]
    public static Task<ResourceContents> ReadClient(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        int id,
        CancellationToken cancellationToken) =>
        ReadEntityAsync(
            clientFactory, httpContextAccessor, appConfig,
            ClientUri(id),
            $"/api/Client/{Positive(id, "client id")}",
            [HaloPsaCacheTags.Client(id)],
            fields: null,
            cancellationToken);

    [McpServerResource(UriTemplate = AssetTemplate, Name = AssetName, Title = "HaloPSA Asset", MimeType = "application/json")]
    [Description("Read a HaloPSA asset (device) by ID with secret-like fields redacted.")]
    public static Task<ResourceContents> ReadAsset(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        int id,
        CancellationToken cancellationToken) =>
        ReadEntityAsync(
            clientFactory, httpContextAccessor, appConfig,
            AssetUri(id),
            $"/api/Asset/{Positive(id, "asset id")}",
            [HaloPsaCacheTags.Asset(id)],
            fields: null,
            cancellationToken);

    [McpServerResource(UriTemplate = KbArticleTemplate, Name = KbArticleName, Title = "HaloPSA KB Article", MimeType = "application/json")]
    [Description("Read a HaloPSA knowledge base article by ID with secret-like fields redacted.")]
    public static Task<ResourceContents> ReadKbArticle(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        int id,
        CancellationToken cancellationToken) =>
        ReadEntityAsync(
            clientFactory, httpContextAccessor, appConfig,
            $"halopsa://kb/{Positive(id, "kb article id").ToString(CultureInfo.InvariantCulture)}",
            $"/api/KBArticle/{id}",
            [HaloPsaCacheTags.Entity("KBArticle", id)],
            fields: null,
            cancellationToken);

    private static async Task<ResourceContents> ReadEntityAsync(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        string uri,
        string endpoint,
        string[] tags,
        string[]? fields,
        CancellationToken cancellationToken) {
        var client = await RequireClientAsync(clientFactory, httpContextAccessor, appConfig, cancellationToken).ConfigureAwait(false);
        try {
            var data = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, endpoint, null, tags, cancellationToken)
                .ConfigureAwait(false);
            var trimmed = fields is null ? data : HaloPsaMcpTools.TrimFields(data, fields);
            var node = JsonSerializer.SerializeToNode(trimmed);
            ApiRedactor.Redact(node);
            var rendered = ApiOutputLimiter.Render(new JsonObject { ["data"] = node }, "data");
            return Text(uri, "application/json", rendered);
        } catch (HaloPsaApiException ex) {
            throw new McpException($"HaloPSA error: {ex.Message}");
        }
    }

    private static async Task<HaloPsaClient> RequireClientAsync(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        CancellationToken cancellationToken) {
        var client = await clientFactory.CreateClientAsync(httpContextAccessor?.HttpContext, cancellationToken).ConfigureAwait(false);
        return client ?? throw new McpException($"Authentication required. Sign in at {HaloPsaMcpConstants.GetLoginUrl(appConfig)}");
    }

    private static int Positive(int id, string label) =>
        id > 0 ? id : throw new McpException($"{label} must be a positive integer.");

    private static TextResourceContents Text(string uri, string mimeType, string text) => new() {
        Uri = uri,
        MimeType = mimeType,
        Text = text
    };
}
