using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

internal partial class HaloPsaMcpTools {
    private static readonly string[] InvoiceSummaryFields = [
        "id", "invoicenumber", "thirdpartyinvoicenumber", "client_id", "client_name", "site_id", "invoice_date", "duedate",
        "total", "tax_total", "amountdue", "amountpaid", "amount_remaining", "status", "status_name", "paymentstatus",
        "datesent", "dateposted", "datepaid", "ticket_id", "contract_ref", "reference", "currency_code"
    ];

    private static readonly string[] InvoiceLineFields = [
        "id", "item_id", "_itemid", "item_code", "item_shortdescription", "item_longdescription", "qty_order", "unit_price",
        "net_amount", "tax_amount", "total_price", "item_recurring", "nominal_code_item"
    ];

    private static readonly string[] ItemSummaryFields = [
        "id", "name", "description", "internalreference", "type", "baseprice", "costprice", "recurringprice", "recurringcost",
        "isrecurringitem", "nominalcode", "taxcode", "inactive"
    ];

    private static readonly string[] QuoteSummaryFields = [
        "id", "title", "client_id", "client_name", "date", "expiry_date", "status", "status_name", "approvalstate", "total",
        "tax_total", "ticket_id", "ticket_summary"
    ];

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List invoices (read-only). Filter by client, ticket, invoice date range or search text.")]
    public static Task<string> HalopsaListInvoices(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Most invoices to return (1-500, default 25)")] int limit = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Ticket ID")] int? ticket_id = null,
        [Description("Invoice date from (ISO 8601)")] string? start_date = null,
        [Description("Invoice date to (ISO 8601)")] string? end_date = null,
        [Description("Search text, e.g. an invoice number")] string? search = null,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var parameters = Filters(("client_id", client_id), ("ticket_id", ticket_id));
            AddText(parameters, "invoicedatestart", start_date);
            AddText(parameters, "invoicedateend", end_date);
            AddText(parameters, "search", search);
            var page = (await HaloPsaPaging.FetchAsync(client, HaloPsaCacheTier.List, "/api/Invoice", parameters, limit, [HaloPsaCacheTags.Collection("Invoice")], cancellationToken)
                    .ConfigureAwait(false))
                .RecheckField("client_id", client_id)
                .RecheckField("ticket_id", ticket_id);
            return RenderRows("invoices", new PagedListResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck), InvoiceSummaryFields);
        }, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get one invoice (read-only) with its lines.")]
    public static Task<string> HalopsaGetInvoice(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Invoice ID")] int id,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var invoice = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/Invoice/{id}",
                new Dictionary<string, string> { ["includedetails"] = "true" }, [HaloPsaCacheTags.Entity("Invoice", id)], cancellationToken).ConfigureAwait(false);
            return RenderData(invoice, [.. InvoiceSummaryFields, "lines", .. InvoiceLineFields, "internal_note", "notes"]);
        }, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List products and services from the item catalogue (read-only), with prices.")]
    public static Task<string> HalopsaListItems(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Most items to return (1-500, default 25)")] int limit = 25,
        [Description("Search text")] string? search = null,
        [Description("Only recurring items")] bool recurring_only = false,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            AddText(parameters, "search", search);
            if (recurring_only) {
                parameters["recurringonly"] = "true";
            }
            var page = await HaloPsaPaging.FetchAsync(client, HaloPsaCacheTier.List, "/api/Item", parameters, limit, [HaloPsaCacheTags.Collection("Item")], cancellationToken)
                .ConfigureAwait(false);
            return RenderRows("items", new PagedListResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck), ItemSummaryFields);
        }, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("List quotes (read-only). Filter by client, ticket, open only or search text.")]
    public static Task<string> HalopsaListQuotes(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Most quotes to return (1-500, default 25)")] int limit = 25,
        [Description("Client ID")] int? client_id = null,
        [Description("Ticket ID")] int? ticket_id = null,
        [Description("Only open quotes")] bool open_only = false,
        [Description("Search text")] string? search = null,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var parameters = Filters(("client_id", client_id), ("ticket_id", ticket_id));
            AddText(parameters, "search", search);
            if (open_only) {
                parameters["open"] = "true";
            }
            var page = (await HaloPsaPaging.FetchAsync(client, HaloPsaCacheTier.List, "/api/Quotation", parameters, limit, [HaloPsaCacheTags.Collection("Quotation")], cancellationToken)
                    .ConfigureAwait(false))
                .RecheckField("client_id", client_id)
                .RecheckField("ticket_id", ticket_id);
            return RenderRows("quotes", new PagedListResult(page.Rows, page.MoreAvailable, page.DroppedByRecheck), QuoteSummaryFields);
        }, cancellationToken);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Get one quote (read-only) with its lines.")]
    public static Task<string> HalopsaGetQuote(
        HaloPsaClientFactory clientFactory,
        IHttpContextAccessor? httpContextAccessor,
        AppConfig appConfig,
        [Description("Quote ID")] int id,
        CancellationToken cancellationToken = default) =>
        WithClient(clientFactory, httpContextAccessor, appConfig, async client => {
            var quote = await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Entity, $"/api/Quotation/{id}",
                new Dictionary<string, string> { ["includedetails"] = "true" }, [HaloPsaCacheTags.Entity("Quotation", id)], cancellationToken).ConfigureAwait(false);
            return RenderData(quote, [.. QuoteSummaryFields, "site_id", "site_name", "user_id", "user_name", "po_ref", "lines", .. InvoiceLineFields, "note"]);
        }, cancellationToken);

    private static Dictionary<string, string> Filters(params (string Name, int? Value)[] filters) =>
        filters.Where(f => f.Value is not null)
            .ToDictionary(f => f.Name, f => f.Value!.Value.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal);

    private static void AddText(Dictionary<string, string> parameters, string name, string? value) {
        if (!string.IsNullOrWhiteSpace(value)) {
            parameters[name] = value.Trim();
        }
    }
}
