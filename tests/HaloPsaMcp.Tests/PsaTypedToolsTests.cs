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

public sealed class PsaTypedToolsTests {
    private static readonly AppConfig AppCfg = new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HaloPsa = new HaloPsaSettings { Url = "https://test.halopsa.com", ClientId = "test-client" }
    };

    private static async Task<(HaloPsaTestHelpers.Fixture Fixture, List<(string Method, string Path, string? Body)> Requests)> CreateFixtureAsync(
        Func<HttpRequestMessage, string?, HttpResponseMessage> respond) {
        var requests = new List<(string Method, string Path, string? Body)>();
        var handler = new StubHttpHandler {
            Responder = req => {
                var body = req.Content is null ? null : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                requests.Add((req.Method.Method, req.RequestUri!.AbsolutePath, body));
                return respond(req, body);
            }
        };
        var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);
        return (fixture, requests);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Link_tickets_sets_parent_id_and_verifies_by_read_back() {
        var (fixture, requests) = await CreateFixtureAsync((req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch {
            ("POST", "/api/Tickets") => Json("""[{"id":20,"parent_id":10}]"""),
            ("GET", "/api/Tickets/20") => Json("""{"id":20,"parent_id":10}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        await using var _ = fixture;

        var result = await HaloPsaMcpTools.HalopsaLinkTickets(fixture.Factory, null, AppCfg, child_ticket_id: 20, parent_ticket_id: 10);
        var doc = JsonElement.Parse(result);

        Assert.True(doc.GetProperty("success").GetBoolean());
        Assert.True(doc.GetProperty("verified_by_read_back").GetBoolean());
        Assert.Equal(10, doc.GetProperty("actual_parent_id").GetInt32());
        Assert.Contains(requests, r => r.Method == "POST" && r.Path == "/api/Tickets" && r.Body!.Contains("\"parent_id\":10", StringComparison.Ordinal));
        await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaLinkTickets(fixture.Factory, null, AppCfg, 10, 10));
    }

    [Fact]
    public async Task List_slas_returns_trimmed_sla_rows() {
        var (fixture, _) = await CreateFixtureAsync((_, _) =>
            Json("""[{"id":1,"name":"Gold SLA","trackslaresponsetime":true,"secret_key":"hidden"}]"""));
        await using var _ = fixture;

        var result = await HaloPsaMcpTools.HalopsaListSlas(fixture.Factory, null, AppCfg);

        Assert.Contains("Gold SLA", result, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Appointment_create_update_and_delete_round_trip() {
        var (fixture, requests) = await CreateFixtureAsync((req, _) => (req.Method.Method, req.RequestUri!.AbsolutePath) switch {
            ("GET", "/api/Agent/me") => Json("""{"id":7}"""),
            ("POST", "/api/Appointment") => Json("""[{"id":55,"subject":"Onsite visit","agent_id":7}]"""),
            ("DELETE", "/api/Appointment/55") => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        await using var _ = fixture;

        var created = await HaloPsaMcpTools.HalopsaCreateAppointment(
            fixture.Factory, null, AppCfg, "Onsite visit", "2026-12-14T16:00:00Z", "2026-12-14T17:00:00Z", ticket_id: 42);
        Assert.Contains("\"id\": 55", created, StringComparison.Ordinal);
        Assert.Contains(requests, r => r.Method == "POST" && r.Path == "/api/Appointment" && r.Body!.Contains("\"agent_id\":7", StringComparison.Ordinal));

        var updated = await HaloPsaMcpTools.HalopsaUpdateAppointment(fixture.Factory, null, AppCfg, 55, complete_status: true);
        Assert.Contains("\"success\": true", updated, StringComparison.Ordinal);
        Assert.Contains(requests, r => r.Method == "POST" && r.Path == "/api/Appointment" && r.Body!.Contains("\"complete_status\":1", StringComparison.Ordinal));

        var deleted = await HaloPsaMcpTools.HalopsaDeleteAppointment(fixture.Factory, null, AppCfg, 55);
        Assert.Contains("\"deleted_id\": 55", deleted, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ToolInputException>(() =>
            HaloPsaMcpTools.HalopsaCreateAppointment(fixture.Factory, null, AppCfg, "Bad", "2026-12-14T17:00:00Z", "2026-12-14T16:00:00Z"));
        await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaUpdateAppointment(fixture.Factory, null, AppCfg, 55));
    }

    [Fact]
    public async Task A_saved_appointment_shows_its_linked_ticket_as_a_reference() {
        var (fixture, _) = await CreateFixtureAsync((_, _) => Json("""
            [{"id":55,"subject":"Onsite visit","contact_address":{"id":3,"line1":"1 Main St"},
              "ticket":{"id":42,"summary":"Printer down","details":"long text","priority":{"id":4,"name":"Low"}}}]
            """));
        await using var _ = fixture;

        var created = JsonNode.Parse(await HaloPsaMcpTools.HalopsaCreateAppointment(
            fixture.Factory, null, AppCfg, "Onsite visit", "2026-12-14T16:00:00Z", "2026-12-14T17:00:00Z", ticket_id: 42, agent_id: 7))!["appointment"]!;

        Assert.Equal("""{"id":42,"summary":"Printer down"}""", created["ticket"]!.ToJsonString());
        Assert.Equal("1 Main St", created["contact_address"]!["line1"]!.GetValue<string>());
        Assert.Equal("Onsite visit", created["subject"]!.GetValue<string>());
    }

    [Fact]
    public async Task Appointment_location_is_sent_as_free_text() {
        var (fixture, requests) = await CreateFixtureAsync((_, _) => Json("""[{"id":55}]"""));
        await using var _ = fixture;

        await HaloPsaMcpTools.HalopsaCreateAppointment(
            fixture.Factory, null, AppCfg, "Onsite visit", "2026-12-14T16:00:00Z", "2026-12-14T17:00:00Z", agent_id: 7, location: "Main office");
        await HaloPsaMcpTools.HalopsaUpdateAppointment(fixture.Factory, null, AppCfg, 55, location: "Branch office");

        var bodies = requests.Where(r => r.Method == "POST" && r.Path == "/api/Appointment")
            .Select(r => JsonNode.Parse(r.Body!)![0]!.AsObject()).ToList();
        Assert.Equal(["Main office", "Branch office"], bodies.Select(b => b["appointment_location_free_text"]!.GetValue<string>()));
        Assert.All(bodies, b => Assert.False(b.ContainsKey("appointment_location")));
    }

    [Fact]
    public async Task Kb_article_create_and_update_validate_and_post() {
        var (fixture, requests) = await CreateFixtureAsync((_, _) => Json("""[{"id":301,"name":"VPN Guide"}]"""));
        await using var _ = fixture;

        await Assert.ThrowsAsync<ToolInputException>(() => HaloPsaMcpTools.HalopsaCreateKbArticle(fixture.Factory, null, AppCfg, "Empty"));
        var created = await HaloPsaMcpTools.HalopsaCreateKbArticle(fixture.Factory, null, AppCfg, "VPN Guide", resolution: "Restart client", tags: "vpn");
        Assert.Contains("\"id\": 301", created, StringComparison.Ordinal);
        Assert.Contains(requests, r => r.Path == "/api/KBArticle" && r.Body!.Contains("\"tag_string\":\"vpn\"", StringComparison.Ordinal));

        var updated = await HaloPsaMcpTools.HalopsaUpdateKbArticle(fixture.Factory, null, AppCfg, 301, inactive: true);
        Assert.Contains("\"success\": true", updated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Asset_create_update_and_user_update_post_expected_payloads() {
        var (fixture, requests) = await CreateFixtureAsync((_, _) => Json("""[{"id":88,"inventory_number":"SRV-1"}]"""));
        await using var _ = fixture;

        var asset = await HaloPsaMcpTools.HalopsaCreateAsset(fixture.Factory, null, AppCfg, assettype_id: 2, client_id: 10, inventory_number: "SRV-1");
        Assert.Contains("\"id\": 88", asset, StringComparison.Ordinal);
        Assert.Contains(requests, r => r.Path == "/api/Asset" && r.Body!.Contains("\"inventory_number\":\"SRV-1\"", StringComparison.Ordinal));

        await HaloPsaMcpTools.HalopsaUpdateAsset(fixture.Factory, null, AppCfg, 88, notes: "Decommissioned", inactive: true);
        Assert.Contains(requests, r => r.Path == "/api/Asset" && r.Body!.Contains("\"inactive\":true", StringComparison.Ordinal));

        await HaloPsaMcpTools.HalopsaUpdateUser(fixture.Factory, null, AppCfg, 19, email: "alex@example.com", is_important_contact: true);
        Assert.Contains(requests, r => r.Path == "/api/Users" && r.Body!.Contains("\"isimportantcontact\":true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task List_recurring_invoices_rechecks_client_filter() {
        var (fixture, _) = await CreateFixtureAsync((_, _) =>
            Json("""{"invoices":[{"id":1,"client_id":10,"reference":"M365"},{"id":2,"client_id":99,"reference":"Wrong"}]}"""));
        await using var _ = fixture;

        var result = await HaloPsaMcpTools.HalopsaListRecurringInvoices(fixture.Factory, null, AppCfg, client_id: 10);
        var doc = JsonNode.Parse(result)!.AsObject();

        Assert.Equal(1, doc["count"]!.GetValue<int>());
        Assert.Equal(1, doc["dropped_by_recheck"]!.GetValue<int>());
        Assert.Contains("M365", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Wrong", result, StringComparison.Ordinal);
    }
}
