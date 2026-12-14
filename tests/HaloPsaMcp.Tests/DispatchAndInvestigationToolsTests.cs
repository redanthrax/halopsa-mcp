using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class DispatchAndInvestigationToolsTests : IDisposable {
    private readonly string? _priorTz = Environment.GetEnvironmentVariable(OrgTimeZone.EnvName);

    public void Dispose() {
        Environment.SetEnvironmentVariable(OrgTimeZone.EnvName, _priorTz);
    }

    [Fact]
    public void MergeIntervals_and_ComputeFreeSlots_handle_overlaps_and_min_duration() {
        var t0 = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);
        var busy = HaloPsaMcpTools.MergeIntervals([
            new HaloPsaMcpTools.TimeInterval(t0.AddHours(1), t0.AddHours(2)),
            new HaloPsaMcpTools.TimeInterval(t0.AddMinutes(90), t0.AddHours(3)), // overlaps -> [09:00, 11:00]
            new HaloPsaMcpTools.TimeInterval(t0.AddHours(5), t0.AddHours(6))      // [13:00, 14:00]
        ]);
        Assert.Equal(2, busy.Count);
        Assert.Equal(t0.AddHours(3), busy[0].End);

        var windows = HaloPsaMcpTools.BuildWorkingWindows(t0, t0.AddHours(9), TimeZoneInfo.Utc, 8, 17, includeWeekends: false);
        var free = HaloPsaMcpTools.ComputeFreeSlots(windows, busy, TimeSpan.FromMinutes(90));
        // Free gaps: [08:00-09:00] (60m, skipped), [11:00-13:00] (120m), [14:00-17:00] (180m)
        Assert.Equal(2, free.Count);
        Assert.Equal(t0.AddHours(3), free[0].Start);
        Assert.Equal(t0.AddHours(5), free[0].End);
        Assert.Equal(t0.AddHours(6), free[1].Start);
        Assert.Equal(t0.AddHours(9), free[1].End);
    }

    [Fact]
    public async Task Agent_availability_returns_free_slots_and_open_ticket_counts() {
        Environment.SetEnvironmentVariable(OrgTimeZone.EnvName, "UTC");
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/api/Agent", StringComparison.Ordinal)) {
                    return JsonOk("""
                        [
                          {"id":10,"name":"Alice","team":"Service Desk","isdisabled":false},
                          {"id":11,"name":"Bob","team":"Service Desk","isdisabled":false},
                          {"id":12,"name":"Disabled Tech","team":"Service Desk","isdisabled":true}
                        ]
                        """);
                }
                if (path.EndsWith("/api/Appointment", StringComparison.Ordinal)) {
                    return JsonOk("""
                        [
                          {"id":1,"agent_id":10,"subject":"Busy all morning","start_date":"2026-12-14T08:00:00Z","end_date":"2026-12-14T15:00:00Z"}
                        ]
                        """);
                }
                if (path.EndsWith("/api/Tickets", StringComparison.Ordinal)) {
                    return JsonOk("""
                        {"tickets":[
                          {"id":101,"agent_id":10,"priority_id":2},
                          {"id":102,"agent_id":10,"priority_id":3},
                          {"id":103,"agent_id":11,"priority_id":3}
                        ]}
                        """);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var (factory, accessor, config) = CreateTestClientFactory(stub);
        var res = JsonElement.Parse(await HaloPsaMcpTools.HalopsaGetAgentAvailability(
            factory, accessor, config,
            start_date: "2026-12-14T08:00:00Z",
            end_date: "2026-12-14T17:00:00Z",
            team: "Service Desk",
            duration_minutes: 60));

        Assert.Equal(2, res.GetProperty("agent_count").GetInt32());
        var agents = res.GetProperty("agents");
        // Bob has more free time (540m) and fewer tickets (1) so he ranks first
        Assert.Equal(11, agents[0].GetProperty("agent_id").GetInt32());
        Assert.Equal(540, agents[0].GetProperty("total_free_minutes").GetInt32());
        Assert.Equal(1, agents[0].GetProperty("open_ticket_count").GetInt32());

        Assert.Equal(10, agents[1].GetProperty("agent_id").GetInt32());
        Assert.Equal(120, agents[1].GetProperty("total_free_minutes").GetInt32());
        Assert.Equal(2, agents[1].GetProperty("open_ticket_count").GetInt32());
    }

    [Fact]
    public async Task Dispatch_board_orders_unassigned_tickets_by_priority_and_tracks_workload() {
        Environment.SetEnvironmentVariable(OrgTimeZone.EnvName, "UTC");
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/api/Tickets", StringComparison.Ordinal)) {
                    return JsonOk("""
                        {"tickets":[
                          {"id":201,"summary":"Low prio unassigned","priority_id":4,"agent_id":0,"team":"Service Desk"},
                          {"id":202,"summary":"Urgent outage","priority_id":1,"agent_id":1,"agent_name":"Unassigned","team":"Service Desk"},
                          {"id":203,"summary":"Assigned P2","priority_id":2,"agent_id":10,"agent_name":"Alice","team":"Service Desk"}
                        ]}
                        """);
                }
                if (path.EndsWith("/api/Agent", StringComparison.Ordinal)) {
                    return JsonOk("""[{"id":10,"name":"Alice","team":"Service Desk"}]""");
                }
                if (path.EndsWith("/api/Appointment", StringComparison.Ordinal)) {
                    return JsonOk("""[{"id":5,"agent_id":10,"subject":"Onsite","start_date":"2026-12-14T10:00:00Z","end_date":"2026-12-14T11:00:00Z","ticket_id":203}]""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var (factory, accessor, config) = CreateTestClientFactory(stub);
        var res = JsonElement.Parse(await HaloPsaMcpTools.HalopsaGetDispatchBoard(
            factory, accessor, config, date: "2026-12-14", team: "Service Desk"));

        Assert.Equal(2, res.GetProperty("unassigned_count").GetInt32());
        Assert.Equal(202, res.GetProperty("unassigned_tickets")[0].GetProperty("id").GetInt32());
        Assert.Equal(201, res.GetProperty("unassigned_tickets")[1].GetProperty("id").GetInt32());
        var alice = res.GetProperty("agents")[0];
        Assert.Equal(1, alice.GetProperty("open_ticket_count").GetInt32());
        Assert.Equal(1, alice.GetProperty("high_priority_count").GetInt32());
        Assert.Equal(1, alice.GetProperty("appointment_count").GetInt32());
    }

    [Fact]
    public async Task Dispatch_ticket_refuses_conflict_unless_allow_overlap_and_verifies_read_back() {
        var ticketPosts = 0;
        var apptPosts = 0;
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/api/Tickets/300", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    var agentId = ticketPosts > 0 ? 10 : 0;
                    return JsonOk($$"""{"id":300,"summary":"VPN down","client_id":5,"site_id":6,"user_id":7,"agent_id":{{agentId}},"team":"Service Desk"}""");
                }
                if (path.EndsWith("/api/Appointment", StringComparison.Ordinal) && req.Method == HttpMethod.Get) {
                    return JsonOk("""[{"id":55,"agent_id":10,"subject":"Existing meeting","start_date":"2026-12-14T16:30:00Z","end_date":"2026-12-14T17:30:00Z"}]""");
                }
                if (path.EndsWith("/api/Tickets", StringComparison.Ordinal) && req.Method == HttpMethod.Post) {
                    ticketPosts++;
                    return JsonOk("""{"id":300}""");
                }
                if (path.EndsWith("/api/Appointment", StringComparison.Ordinal) && req.Method == HttpMethod.Post) {
                    apptPosts++;
                    return JsonOk("""{"id":888}""");
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var (factory, accessor, config) = CreateTestClientFactory(stub);

        // Overlapping window refused when allow_overlap=false
        var conflict = JsonElement.Parse(await HaloPsaMcpTools.HalopsaDispatchTicket(
            factory, accessor, config, ticket_id: 300, agent_id: 10,
            start_date: "2026-12-14T16:00:00Z", end_date: "2026-12-14T17:00:00Z", allow_overlap: false));
        Assert.False(conflict.GetProperty("dispatched").GetBoolean());
        Assert.True(conflict.GetProperty("conflict").GetBoolean());
        Assert.Equal(55, conflict.GetProperty("conflicting_appointments")[0].GetProperty("id").GetInt32());
        Assert.Equal(0, ticketPosts);
        Assert.Equal(0, apptPosts);

        // Succeeds with allow_overlap=true and verifies read-back
        var ok = JsonElement.Parse(await HaloPsaMcpTools.HalopsaDispatchTicket(
            factory, accessor, config, ticket_id: 300, agent_id: 10,
            start_date: "2026-12-14T16:00:00Z", end_date: "2026-12-14T17:00:00Z", team: "Service Desk", allow_overlap: true));
        Assert.True(ok.GetProperty("dispatched").GetBoolean());
        Assert.True(ok.GetProperty("assignment_verified").GetBoolean());
        Assert.Equal(888, ok.GetProperty("appointment_id").GetInt32());
        Assert.Equal(1, ticketPosts);
        Assert.Equal(1, apptPosts);
    }

    [Fact]
    public async Task Custom_fields_and_child_tickets_filter_and_redact_cleanly() {
        var stub = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/api/Tickets/400", StringComparison.Ordinal)) {
                    return JsonOk("""
                        {
                          "id": 400,
                          "summary": "Quarantine release",
                          "customfields": [
                            {"id":1,"name":"CFMessageId","label":"Message ID","value":"msg-99","display":"msg-99"},
                            {"id":2,"name":"CFApiToken","label":"API Token","value":"ghp_123456789012345678901234567890123456","display":"ghp_123456789012345678901234567890123456"},
                            {"id":3,"name":"CFEmpty","label":"Empty Field","value":"","display":""}
                          ]
                        }
                        """);
                }
                if (path.EndsWith("/api/Tickets", StringComparison.Ordinal)) {
                    return JsonOk("""
                        {"tickets":[
                          {"id":401,"parent_id":400,"summary":"Child 1"},
                          {"id":402,"parent_id":999,"summary":"Wrong parent should be dropped"}
                        ]}
                        """);
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        };

        var (factory, accessor, config) = CreateTestClientFactory(stub);

        var cf = JsonElement.Parse(await HaloPsaMcpTools.HalopsaGetTicketCustomFields(factory, accessor, config, 400));
        Assert.Equal(2, cf.GetProperty("count").GetInt32());
        var fields = cf.GetProperty("custom_fields");
        Assert.Equal("msg-99", fields[0].GetProperty("value").GetString());
        Assert.DoesNotContain("ghp_123456", fields[1].GetRawText(), StringComparison.Ordinal);

        var cfAll = JsonElement.Parse(await HaloPsaMcpTools.HalopsaGetTicketCustomFields(factory, accessor, config, 400, include_empty: true));
        Assert.Equal(3, cfAll.GetProperty("count").GetInt32());

        var children = JsonElement.Parse(await HaloPsaMcpTools.HalopsaListChildTickets(factory, accessor, config, 400));
        Assert.Equal(1, children.GetProperty("child_tickets").GetArrayLength());
        Assert.Equal(401, children.GetProperty("child_tickets")[0].GetProperty("id").GetInt32());
    }

    [Fact]
    public void Dispatch_prompts_are_gated_by_tickets_and_time_toolsets() {
        var both = McpToolsets.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [McpToolsets.ToolsetsEnv] = "tickets,time" }).Build());
        var ticketsOnly = McpToolsets.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [McpToolsets.ToolsetsEnv] = "tickets" }).Build());

        Assert.True(HaloPsaMcpPrompts.IsAllowed(HaloPsaMcpPrompts.DispatchTicketName, both));
        Assert.True(HaloPsaMcpPrompts.IsAllowed(HaloPsaMcpPrompts.DispatchBoardName, both));
        Assert.False(HaloPsaMcpPrompts.IsAllowed(HaloPsaMcpPrompts.DispatchTicketName, ticketsOnly));
        Assert.False(HaloPsaMcpPrompts.IsAllowed(HaloPsaMcpPrompts.DispatchBoardName, ticketsOnly));
    }

    private static (HaloPsaClientFactory Factory, IHttpContextAccessor Accessor, AppConfig Config) CreateTestClientFactory(StubHttpHandler stub) {
        var config = new AppConfig {
            AuthBaseUrl = "http://localhost:3000",
            PublicBaseUrl = "http://localhost:3000",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.example", ClientId = "client" }
        };
        var haloConfig = new HaloPsaConfig { Url = "https://tenant.halopsa.example", ClientId = "client" };
        var httpFactory = new SingleHttpClientFactory(new HttpClient(stub));
        var tokenStore = new StubTokenStore();
        var authService = new McpAuthenticationService(tokenStore, NullLogger<McpAuthenticationService>.Instance);
        var refresher = new HaloPsaTokenRefresher(haloConfig, tokenStore, httpFactory, NullLogger<HaloPsaTokenRefresher>.Instance);
        var factory = new HaloPsaClientFactory(haloConfig, authService, tokenStore, httpFactory, refresher, NullLoggerFactory.Instance);
        var httpContext = new DefaultHttpContext();
        authService.StoreSessionInContext(httpContext, "sess-1", "halo-jwt", null, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());
        return (factory, new HttpContextAccessor { HttpContext = httpContext }, config);
    }

    private static HttpResponseMessage JsonOk(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
