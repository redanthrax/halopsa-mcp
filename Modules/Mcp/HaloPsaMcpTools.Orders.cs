using System.ComponentModel;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private static readonly string[] SupplierSummaryFields = [
        "id", "name", "contact_name", "email_address", "ordering_email_address", "phone_number", "accounts_id", "contract_count", "inactive"
    ];

    private static readonly string[] PurchaseOrderSummaryFields = [
        "id", "title", "po_ref", "3rd_party_ponumber", "supplier_id", "supplier_name", "client_id", "client_name", "site_id", "ticket_id",
        "status", "status_name", "approval_status", "goodsin_status", "date", "datesent", "total", "assigned_agent", "assigned_agent_name"
    ];

    private static readonly string[] SalesOrderSummaryFields = [
        "id", "title", "summary", "po_number", "client_id", "client_name", "site_id", "ticket_id", "status", "status_name", "open_status",
        "ship_status", "date", "ship_date", "invoicenumber", "total", "cost", "profit", "assigned_agent", "assigned_agent_name", "currency_code"
    ];

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get one product or service from the item catalogue (read-only), with its prices and stock details.")]
    public static Task<string> HalopsaGetItem(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Item ID (halopsa_list_items)")] int id,
        CancellationToken cancellationToken = default) =>
        GetRecordAsync(clientFactory, httpContextAccessor, appConfig, "Item", id, null, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get one recurring invoice (read-only) with its lines and schedule.")]
    public static Task<string> HalopsaGetRecurringInvoice(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Recurring invoice ID (halopsa_list_recurring_invoices); HaloPSA uses negative IDs for these")] int id,
        CancellationToken cancellationToken = default) =>
        GetRecordAsync(clientFactory, httpContextAccessor, appConfig, "RecurringInvoice", id, null, cancellationToken, allowNegativeId: true);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List suppliers (read-only). Filter with search.")]
    public static Task<string> HalopsaListSuppliers(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Most suppliers to return (1-500, default 25)")] int limit = 25,
        [Description("Search text")] string? search = null,
        [Description("Include inactive suppliers")] bool include_inactive = false,
        CancellationToken cancellationToken = default) {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        AddText(parameters, "search", search);
        AddFlag(parameters, "includeinactive", include_inactive);
        return ListRecordsAsync(clientFactory, httpContextAccessor, appConfig, "Supplier", "suppliers", SupplierSummaryFields,
            parameters, limit, page => page, cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get one supplier (read-only). Portal credentials are redacted.")]
    public static Task<string> HalopsaGetSupplier(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Supplier ID (halopsa_list_suppliers)")] int id,
        CancellationToken cancellationToken = default) =>
        GetRecordAsync(clientFactory, httpContextAccessor, appConfig, "Supplier", id, null, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List purchase orders (read-only). Filter by supplier, client, ticket, open only, awaiting approval or search text.")]
    public static Task<string> HalopsaListPurchaseOrders(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Most purchase orders to return (1-500, default 25)")] int limit = 25,
        [Description("Supplier ID")] int? supplier_id = null,
        [Description("Client ID")] int? client_id = null,
        [Description("Ticket ID")] int? ticket_id = null,
        [Description("Only open purchase orders")] bool open_only = false,
        [Description("Only purchase orders awaiting approval")] bool awaiting_approval = false,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) {
        var parameters = Filters(("supplier_id", supplier_id), ("client_id", client_id), ("ticket_id", ticket_id));
        AddText(parameters, "search", search);
        AddFlag(parameters, "open", open_only);
        AddFlag(parameters, "awaiting_approval", awaiting_approval);
        return ListRecordsAsync(clientFactory, httpContextAccessor, appConfig, "PurchaseOrder", "purchase_orders", PurchaseOrderSummaryFields,
            parameters, limit,
            page => page.RecheckField("supplier_id", supplier_id).RecheckField("client_id", client_id).RecheckField("ticket_id", ticket_id),
            cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get one purchase order (read-only) with its lines.")]
    public static Task<string> HalopsaGetPurchaseOrder(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Purchase order ID (halopsa_list_purchase_orders)")] int id,
        CancellationToken cancellationToken = default) =>
        GetRecordAsync(clientFactory, httpContextAccessor, appConfig, "PurchaseOrder", id, null, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List sales orders (read-only). Filter by client, ticket, open only, still to be ordered or invoiced, or search text.")]
    public static Task<string> HalopsaListSalesOrders(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Most sales orders to return (1-500, default 25)")] int limit = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Ticket ID")] int? ticket_id = null,
        [Description("Only open sales orders")] bool open_only = false,
        [Description("Only orders with items still to be ordered from suppliers")] bool needs_ordering = false,
        [Description("Only orders with items still to be invoiced")] bool needs_invoicing = false,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) {
        var parameters = Filters(("client_id", client_id), ("ticket_id", ticket_id));
        AddText(parameters, "search", search);
        AddFlag(parameters, "open", open_only);
        AddFlag(parameters, "needsordering", needs_ordering);
        AddFlag(parameters, "needsinvoicing", needs_invoicing);
        return ListRecordsAsync(clientFactory, httpContextAccessor, appConfig, "SalesOrder", "sales_orders", SalesOrderSummaryFields,
            parameters, limit, page => page.RecheckField("client_id", client_id).RecheckField("ticket_id", ticket_id), cancellationToken);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get one sales order (read-only) with its lines.")]
    public static Task<string> HalopsaGetSalesOrder(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Sales order ID (halopsa_list_sales_orders)")] int id,
        CancellationToken cancellationToken = default) =>
        GetRecordAsync(clientFactory, httpContextAccessor, appConfig, "SalesOrder", id, null, cancellationToken);

    private static void AddFlag(Dictionary<string, string> parameters, string name, bool value) {
        if (value) {
            parameters[name] = "true";
        }
    }

    private static Task<string> ListRecordsAsync(
        HaloPsaClientFactory clientFactory, IHttpContextAccessor? httpContextAccessor, AppConfig appConfig,
        string area, string key, string[] fields, Dictionary<string, string> parameters, int limit, Func<PagedRows, PagedRows> recheck,
        CancellationToken cancellationToken) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var page = recheck(await HaloPsaPaging.FetchAsync(client, HaloPsaCacheTier.List, "/api/" + area, parameters, limit,
                [HaloPsaCacheTags.Collection(area)], cancellationToken).ConfigureAwait(false));
            return RenderRows(key, new PagedListResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck), fields);
        }, cancellationToken);
}
