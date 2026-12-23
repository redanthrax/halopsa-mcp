using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class RecordToolsTests : IAsyncDisposable {
    private static readonly AppConfig AppCfg = new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HaloPsa = new HaloPsaSettings { Url = "https://test.halopsa.com", ClientId = "test-client" }
    };

    private readonly List<(string Method, string Path, string Query, JsonNode? Body)> _requests = [];
    private HaloPsaTestHelpers.Fixture? _fixture;

    public async ValueTask DisposeAsync() {
        if (_fixture is not null) {
            await _fixture.DisposeAsync();
        }
    }

    private async Task<HaloPsaClientFactory> FactoryAsync(Func<string, string, string?> respond) {
        _fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(new StubHttpHandler {
            Responder = req => {
                var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                _requests.Add((req.Method.Method, req.RequestUri!.AbsolutePath, req.RequestUri.Query, body is null ? null : JsonNode.Parse(body)));
                return respond(req.Method.Method, req.RequestUri.AbsolutePath) is { } json
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }
        });
        return _fixture.Factory;
    }

    private JsonObject Posted(string path) => _requests.Single(r => r.Method == "POST" && r.Path == path).Body![0]!.AsObject();

    [Fact]
    public async Task Creating_a_client_names_its_site_and_never_sends_a_welcome_email() {
        var factory = await FactoryAsync((method, _) => method == "POST" ? """[{"id":12,"name":"Example Corp"}]""" : """{"id":12,"name":"Example Corp"}""");

        var result = JsonNode.Parse(await HaloPsaMcpTools.HalopsaCreateClient(
            factory, null, AppCfg, "Example Corp", contact_name: "Alex Doe", contact_email: "alex@example.com"))!;

        var body = Posted("/api/Client");
        Assert.Equal("Main", body["newclient_sitename"]!.GetValue<string>());
        Assert.False(body["newclient_sendwelcomeemail"]!.GetValue<bool>());
        Assert.True(result["success"]!.GetValue<bool>());
        Assert.Equal(12, result["id"]!.GetValue<int>());
        await Assert.ThrowsAsync<ToolInputException>(() =>
            HaloPsaMcpTools.HalopsaCreateClient(factory, null, AppCfg, "Example Corp", contact_email: "alex@example.com"));
    }

    [Fact]
    public async Task A_field_HaloPSA_drops_is_reported_instead_of_success() {
        var factory = await FactoryAsync((method, _) => method == "POST" ? """[{"id":12}]""" : """{"id":12,"name":"Example Corp","inactive":false}""");

        var result = JsonNode.Parse(await HaloPsaMcpTools.HalopsaUpdateClient(factory, null, AppCfg, 12, name: "Example Corp", inactive: true))!;

        Assert.False(result["success"]!.GetValue<bool>());
        Assert.Equal("inactive", Assert.Single(result["read_back"]!["not_applied"]!.AsArray())!["field"]!.GetValue<string>());
        await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaUpdateClient(factory, null, AppCfg, 12));
    }

    [Fact]
    public async Task A_failed_read_back_does_not_hide_that_the_write_happened() {
        var factory = await FactoryAsync((method, _) => method == "POST" ? """[{"id":12}]""" : null);

        var result = JsonNode.Parse(await HaloPsaMcpTools.HalopsaUpdateClient(factory, null, AppCfg, 12, name: "Example Corp"))!;

        Assert.True(result["success"]!.GetValue<bool>());
        Assert.Equal(0, result["read_back"]!["checked"]!.GetValue<int>());
        Assert.NotNull(result["read_back"]!["error"]);
    }

    [Fact]
    public async Task Updating_one_address_line_keeps_the_others() {
        var factory = await FactoryAsync((method, _) => method == "POST"
            ? """[{"id":7}]"""
            : """{"id":7,"delivery_address":{"id":3,"line1":"1 Main St","line3":"Springfield","postcode":"98101"}}""");

        await HaloPsaMcpTools.HalopsaUpdateSite(factory, null, AppCfg, 7, address_line1: "2 Oak Ave");

        Assert.Equal("""{"id":3,"line1":"2 Oak Ave","line3":"Springfield","postcode":"98101"}""",
            Posted("/api/Site")["delivery_address"]!.ToJsonString());
    }

    [Fact]
    public async Task Creating_a_site_sends_the_address() {
        var factory = await FactoryAsync((_, _) => """[{"id":7}]""");

        await HaloPsaMcpTools.HalopsaCreateSite(factory, null, AppCfg, 12, "Branch", city: "Springfield", postcode: "98101");

        Assert.Equal("""{"client_id":12,"name":"Branch","delivery_address":{"line3":"Springfield","postcode":"98101"}}""",
            Posted("/api/Site").ToJsonString());
    }

    [Fact]
    public async Task Creating_a_quote_sends_its_lines_and_reports_a_dropped_quantity() {
        var factory = await FactoryAsync((method, _) => method == "POST"
            ? """[{"id":5}]"""
            : """{"id":5,"client_id":12,"title":"Refresh","lines":[{"name":"Laptop","item_id":3,"quantity":0,"price":1200,"baseprice":1200,"costprice":900}]}""");
        var lines = JsonElement.Parse("""[{"name":"Laptop","item_id":3,"quantity":2,"price":1200,"cost":900,"description":"16 GB"}]""");

        var result = JsonNode.Parse(await HaloPsaMcpTools.HalopsaCreateQuote(factory, null, AppCfg, 12, "Refresh", lines))!;

        Assert.Equal("""{"client_id":12,"title":"Refresh","lines":[{"name":"Laptop","quantity":2,"price":1200,"baseprice":1200,"costprice":900,"item_id":3,"long_description":"16 GB"}]}""",
            Posted("/api/Quotation").ToJsonString());
        Assert.False(result["success"]!.GetValue<bool>());
        Assert.Equal("lines[0].quantity", Assert.Single(result["read_back"]!["not_applied"]!.AsArray())!["field"]!.GetValue<string>());
    }

    [Fact]
    public async Task Getting_a_quote_returns_its_contact_and_purchase_order_reference() {
        var factory = await FactoryAsync((_, _) => """{"id":5,"user_id":8,"user_name":"Pat Example","po_ref":"PO-1","lines":[],"change_seq":2}""");

        var quote = JsonNode.Parse(await HaloPsaMcpTools.HalopsaGetQuote(factory, null, AppCfg, 5))!["data"]!;

        Assert.Equal("""{"id":5,"user_id":8,"user_name":"Pat Example","po_ref":"PO-1","lines":[]}""", quote.ToJsonString());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"name":"Laptop","quantity":1,"price":1}""")]
    [InlineData("""[{"quantity":1,"price":1}]""")]
    [InlineData("""[{"name":"Laptop","price":1}]""")]
    [InlineData("""[{"name":"Laptop","quantity":0,"price":1}]""")]
    [InlineData("""[{"name":"Laptop","quantity":1}]""")]
    [InlineData("""[{"name":"Laptop","quantity":1,"price":-1}]""")]
    [InlineData("""[{"name":"Laptop","quantity":1,"price":1,"qty":4}]""")]
    [InlineData("\"not json\"")]
    public async Task Bad_quote_lines_are_refused_before_anything_is_sent(string lines) {
        var factory = await FactoryAsync((_, _) => "[]");

        await Assert.ThrowsAsync<ToolInputException>(() =>
            HaloPsaMcpTools.HalopsaCreateQuote(factory, null, AppCfg, 12, "Refresh", JsonElement.Parse(lines)));

        Assert.Empty(_requests);
    }

    [Fact]
    public async Task Updating_a_quote_sends_only_what_changed_and_never_lines() {
        var factory = await FactoryAsync((method, _) => method == "POST" ? """[{"id":5}]""" : """{"id":5,"title":"Renamed"}""");

        await HaloPsaMcpTools.HalopsaUpdateQuote(factory, null, AppCfg, 5, title: "Renamed");

        Assert.Equal("""{"id":5,"title":"Renamed"}""", Posted("/api/Quotation").ToJsonString());
        await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaUpdateQuote(factory, null, AppCfg, 5));
        await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaUpdateQuote(factory, null, AppCfg, 5, expiry_date: "soon"));
    }

    public static TheoryData<string, Func<HaloPsaClientFactory, Task<string>>> Details => new() {
        { "/api/Site/9", f => HaloPsaMcpTools.HalopsaGetSite(f, null, AppCfg, 9) },
        { "/api/ClientContract/9", f => HaloPsaMcpTools.HalopsaGetContract(f, null, AppCfg, 9) },
        { "/api/Item/9", f => HaloPsaMcpTools.HalopsaGetItem(f, null, AppCfg, 9) },
        { "/api/RecurringInvoice/-9", f => HaloPsaMcpTools.HalopsaGetRecurringInvoice(f, null, AppCfg, -9) },
        { "/api/Supplier/9", f => HaloPsaMcpTools.HalopsaGetSupplier(f, null, AppCfg, 9) },
        { "/api/PurchaseOrder/9", f => HaloPsaMcpTools.HalopsaGetPurchaseOrder(f, null, AppCfg, 9) },
        { "/api/SalesOrder/9", f => HaloPsaMcpTools.HalopsaGetSalesOrder(f, null, AppCfg, 9) }
    };

    [Theory]
    [MemberData(nameof(Details))]
    public async Task Record_reads_include_details_and_redact_secrets(string path, Func<HaloPsaClientFactory, Task<string>> read) {
        var factory = await FactoryAsync((_, _) => """{"id":9,"name":"Example","portal_password":"hunter2"}""");

        var result = await read(factory);

        var request = Assert.Single(_requests);
        Assert.Equal(path, request.Path);
        Assert.Contains("includedetails=true", request.Query, StringComparison.Ordinal);
        Assert.Contains("Example", result, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Order_lists_send_their_filters_and_drop_other_clients() {
        var factory = await FactoryAsync((_, path) => path switch {
            "/api/PurchaseOrder" => """{"record_count":2,"purchaseorders":[{"id":1,"client_id":10,"title":"Laptops"},{"id":2,"client_id":99,"title":"Wrong"}]}""",
            "/api/SalesOrder" => """{"record_count":1,"salesorders":[{"id":3,"client_id":10,"title":"Refresh"}]}""",
            _ => """{"record_count":1,"suppliers":[{"id":4,"name":"Example Supplier","portal_password":"hunter2"}]}"""
        });

        var purchases = await HaloPsaMcpTools.HalopsaListPurchaseOrders(factory, null, AppCfg, client_id: 10, open_only: true, awaiting_approval: true);
        var sales = await HaloPsaMcpTools.HalopsaListSalesOrders(factory, null, AppCfg, client_id: 10, needs_invoicing: true);
        var suppliers = await HaloPsaMcpTools.HalopsaListSuppliers(factory, null, AppCfg, search: "example");

        Assert.Contains("Laptops", purchases, StringComparison.Ordinal);
        Assert.DoesNotContain("Wrong", purchases, StringComparison.Ordinal);
        Assert.Contains("Refresh", sales, StringComparison.Ordinal);
        Assert.Contains("Example Supplier", suppliers, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", suppliers, StringComparison.Ordinal);
        Assert.Contains("open=true", _requests[0].Query, StringComparison.Ordinal);
        Assert.Contains("awaiting_approval=true", _requests[0].Query, StringComparison.Ordinal);
        Assert.Contains("needsinvoicing=true", _requests[1].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ticket_summary_adds_up_each_breakdown() {
        var factory = await FactoryAsync((_, _) => """
            [{"report":{"rows":[
              {"client":"Example Corp","agent":"Alex","team":"Desk","priority":"High","status":"New","tickets":"3","overdue":"1","unassigned":"0","stale":"2"},
              {"client":"Example Corp","agent":null,"team":"Desk","priority":"Low","status":"New","tickets":"4","overdue":"0","unassigned":"4","stale":"0"},
              {"client":"Acme","agent":"Alex","team":"Desk","priority":"Low","status":"On Hold","tickets":"1","overdue":"1","unassigned":"0","stale":"1"}]}}]
            """);

        var summary = JsonNode.Parse(await HaloPsaMcpTools.HalopsaTicketSummary(factory, null, AppCfg))!;

        Assert.Equal("""{"open":8,"overdue":2,"unassigned":4,"stale":3}""", summary["totals"]!.ToJsonString());
        Assert.Equal("""{"name":"Example Corp","open":7,"overdue":1,"unassigned":4,"stale":2}""", summary["by_client"]![0]!.ToJsonString());
        Assert.Equal(["(none)", "Alex"], summary["by_agent"]!.AsArray().Select(a => a!["name"]!.GetValue<string>()));
        await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaTicketSummary(factory, null, AppCfg, stale_days: 0));
    }

    [Fact]
    public void Ticket_summary_sql_passes_the_guard_and_applies_filters() {
        var sql = HaloPsaMcpTools.TicketSummarySql(12, 7, 14);

        Assert.True(SqlGuard.Inspect(sql).Ok);
        Assert.Contains("f.Areaint = 12", sql, StringComparison.Ordinal);
        Assert.Contains("f.Assignedtoint = 7", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("f.Areaint = ", HaloPsaMcpTools.TicketSummarySql(null, null, 7).Split("WHERE")[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Approvals_default_to_the_signed_in_agents_own() {
        var factory = await FactoryAsync((_, _) => """[{"ticket_id":42,"seq":1,"name":"Change approval"}]""");

        Assert.Contains("Change approval", await HaloPsaMcpTools.HalopsaListTicketApprovals(factory, null, AppCfg), StringComparison.Ordinal);
        await HaloPsaMcpTools.HalopsaListTicketApprovals(factory, null, AppCfg, ticket_id: 42);

        Assert.Equal(["?mine=true", "?ticket_id=42"], _requests.Select(r => r.Query.Replace("tenant=test&", "", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Canned_texts_are_searched_by_name_group_and_body() {
        var factory = await FactoryAsync((_, _) => """
            [{"id":1,"name":"Password reset","text":"Your password was reset"},{"id":2,"name":"Closing","text":"Thanks"},{"id":3,"name":"VPN","group_name":"Password help"}]
            """);

        var result = JsonNode.Parse(await HaloPsaMcpTools.HalopsaListCannedTexts(factory, null, AppCfg, search: "PASSWORD"))!;

        Assert.Equal([1, 3], result["canned_texts"]!.AsArray().Select(t => t!["id"]!.GetValue<int>()));
    }
}
