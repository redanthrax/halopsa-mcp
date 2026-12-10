using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Appointments;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Agents;
using HaloPsaMcp.Modules.HaloPsa.Queries.Appointments;
using HaloPsaMcp.Modules.HaloPsa.Queries.Assets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Clients;
using HaloPsaMcp.Modules.HaloPsa.Queries.Contracts;
using HaloPsaMcp.Modules.HaloPsa.Queries.KnowledgeBase;
using HaloPsaMcp.Modules.HaloPsa.Queries.Projects;
using HaloPsaMcp.Modules.HaloPsa.Queries.Reports;
using HaloPsaMcp.Modules.HaloPsa.Queries.Sites;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Users;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class HaloPsaHandlerRequestTests {
    private sealed record Case(object Message, string Method, string Path, string[] Query, string[] Body, string Response = """[{"id":1}]""");

    private static readonly Dictionary<string, Case> Cases = new() {
        ["agents"] = new(new ListAgentsQuery(5, "bob"), "GET", "/api/Agent", ["pageinate=true", "page_no=1", "page_size=5", "search=bob"], []),
        ["agents page cap"] = new(new ListAgentsQuery(500), "GET", "/api/Agent", ["pageinate=true", "page_size=100"], []),
        ["appointments"] = new(new ListAppointmentsQuery(5, 7, "2026-01-01", "2026-01-02"), "GET", "/api/Appointment",
            ["pageinate=true", "page_size=5", "agents=7", "start_date=2026-01-01", "end_date=2026-01-02"], []),
        ["asset"] = new(new GetAssetQuery(42), "GET", "/api/Asset/42", [], []),
        ["assets"] = new(new ListAssetsQuery(5, 9, "laptop"), "GET", "/api/Asset", ["pageinate=true", "page_no=1", "page_size=5", "client_id=9", "search=laptop"], []),
        ["client"] = new(new GetClientQuery(42), "GET", "/api/Client/42", [], []),
        ["clients"] = new(new ListClientsQuery(5, "acme"), "GET", "/api/Client", ["pageinate=true", "page_size=5", "search=acme"], []),
        ["contracts"] = new(new ListContractsQuery(5, 9, "msa"), "GET", "/api/ClientContract", ["pageinate=true", "page_size=5", "client_id=9", "search=msa"], []),
        ["kb article"] = new(new GetKbArticleQuery(42), "GET", "/api/KBArticle/42", [], []),
        ["kb articles"] = new(new ListKbArticlesQuery(5, "vpn"), "GET", "/api/KBArticle", ["pageinate=true", "page_size=5", "search=vpn"], []),
        ["opportunities"] = new(new ListOpportunitiesQuery(5, 9, "renewal"), "GET", "/api/Opportunities",
            ["pageinate=true", "page_size=5", "client_id=9", "search=renewal"], []),
        ["report definition"] = new(new GetReportDefinitionQuery(42), "GET", "/api/Report/42", [], []),
        ["reports"] = new(new ListReportsQuery(5, "sla"), "GET", "/api/Report", ["pageinate=true", "page_size=5", "search=sla"], []),
        ["surveys"] = new(new ListSurveysQuery(5, 11), "GET", "/api/Feedback", [], []),
        ["run report"] = new(new RunReportQuery(42, 10, "2026-01-01", "2026-01-31", null, 9), "GET", "/api/Report/42",
            ["loadreport=true", "reportingperiodstartdate=2026-01-01", "reportingperiodenddate=2026-01-31", "client_id=9"], [],
            Response: """{"id":42,"name":"Open tickets","report":{"loaded":true,"rows":[{"a":1}],"table_html":"<table/>"}}"""),
        ["sites"] = new(new ListSitesQuery(9, 5), "GET", "/api/Site", ["client_id=9", "pageinate=true", "page_size=5"], []),
        ["users"] = new(new ListUsersQuery(5, 9, "ann"), "GET", "/api/Users", ["pageinate=true", "page_size=5", "client_id=9", "search=ann"], []),
        ["ticket"] = new(new GetTicketQuery(42), "GET", "/api/Tickets/42", [], []),
        ["actions"] = new(new ListActionsQuery(11, 5), "GET", "/api/Actions", ["ticket_id=11", "count=5", "pageinate=true", "page_size=5"], []),
        ["appointments for all agents"] = new(new ListAppointmentsQuery(5, AllAgents: true), "GET", "/api/Appointment", ["pageinate=true", "page_size=5"], []),
        ["timesheet"] = new(new GetTimesheetQuery(42, 7, "2026-01-01", 480), "GET", "/api/Timesheet/42", ["agent_id=7", "date=2026-01-01", "utcoffset=480"], []),
        ["timesheet events"] = new(new ListTimesheetEventsQuery("2026-01-01", "2026-01-02", 7), "GET", "/api/TimesheetEvent",
            ["start_date=2026-01-01", "end_date=2026-01-02", "agent_id=7"], []),
        ["delete timesheet event"] = new(new DeleteTimesheetEventCommand(42), "DELETE", "/api/TimesheetEvent/42", [], []),
        ["create ticket"] = new(new CreateTicketCommand(new CreateTicketRequest { Summary = "Printer down", ClientId = 9, Category = "Hardware", Impact = 3 }),
            "POST", "/api/Tickets", [], ["[{", "\"summary\":\"Printer down\"", "\"client_id\":9", "\"category_1\":\"Hardware\"", "\"impact\":3", "\"sendack\":false"]),
        ["create timesheet"] = new(new CreateTimesheetCommand(7, "2026-01-01", null, null, 480),
            "POST", "/api/Timesheet", ["utcoffset=480"], ["\"agent_id\":7", "\"date\":\"2026-01-01\""]),
        ["upsert timesheet event"] = new(new UpsertTimesheetEventCommand(new TimesheetEventRequest(TicketId: 11, AgentId: 7, TimeTaken: 0.5)),
            "POST", "/api/TimesheetEvent", [], ["\"ticket_id\":11", "\"timetaken\":0.5", "\"event_type\":0"]),
        ["update timesheet event keeps its type"] = new(new UpsertTimesheetEventCommand(new TimesheetEventRequest(Id: 5, Note: "x")),
            "POST", "/api/TimesheetEvent", [], ["\"id\":5", "\"event_type\":null"]),
        ["timesheet break"] = new(new UpsertTimesheetEventCommand(new TimesheetEventRequest(AgentId: 7, BreakType: 2, StartDate: "2026-01-01T20:00:00Z")),
            "POST", "/api/TimesheetEvent", [], ["\"break_type\":2", "\"event_type\":1"]),
        ["upsert timesheet event with a type"] = new(new UpsertTimesheetEventCommand(new TimesheetEventRequest(AgentId: 7, EventType: 3, Note: "x")),
            "POST", "/api/TimesheetEvent", [], ["\"event_type\":3"]),
        ["update timesheet"] = new(new UpdateTimesheetCommand(42, 480, "2026-01-01T08:00:00Z", null, false, true, false, false),
            "POST", "/api/Timesheet", [], ["\"start_time\":\"2026-01-01T08:00:00Z\"", "\"_approve\":true"],
            Response: """{"id":42,"agent_id":7}"""),
    };

    public static TheoryData<string> CaseNames => new(Cases.Keys);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Handler_sends_the_expected_HaloPsa_request(string name) {
        var expected = Cases[name];
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(expected.Response, Encoding.UTF8, "application/json")
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var result = await InvokeHandlerAsync(expected.Message, fixture.Factory, fixture.ContextAccessor);

        Assert.NotNull(result);
        var request = handler.LastRequest!;
        Assert.Equal(expected.Method, request.Method.Method);
        Assert.Equal(expected.Path, request.RequestUri!.AbsolutePath);
        var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
        foreach (var pair in expected.Query) {
            var (key, value) = (pair[..pair.IndexOf('=', StringComparison.Ordinal)], pair[(pair.IndexOf('=', StringComparison.Ordinal) + 1)..]);
            Assert.True(query.TryGetValue(key, out var actual), $"missing query parameter '{key}'");
            Assert.Equal(value, actual.ToString());
        }
        foreach (var fragment in expected.Body) {
            Assert.Contains(fragment, handler.LastRequestBody ?? "", StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_new_timesheet_event_without_a_ticket_or_type_is_refused_before_HaloPSA() {
        var handler = new StubHttpHandler();
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var ex = await Assert.ThrowsAsync<ToolInputException>(() =>
            InvokeHandlerAsync(new UpsertTimesheetEventCommand(new TimesheetEventRequest(Note: "x")), fixture.Factory, fixture.ContextAccessor));

        Assert.Contains("ticket_id", ex.Message, StringComparison.Ordinal);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task A_break_with_another_event_type_is_refused_before_HaloPSA() {
        var handler = new StubHttpHandler();
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var ex = await Assert.ThrowsAsync<ToolInputException>(() =>
            InvokeHandlerAsync(new UpsertTimesheetEventCommand(new TimesheetEventRequest(EventType: 0, BreakType: 1)), fixture.Factory, fixture.ContextAccessor));

        Assert.Contains("break_type", ex.Message, StringComparison.Ordinal);
        Assert.Null(handler.LastRequest);
    }

    public static TheoryData<string, object, string, string> SignedInAgentDefaults => new() {
        { "timesheet events", new ListTimesheetEventsQuery("2026-01-01", "2026-01-02", null), "/api/TimesheetEvent", "agent_id=5" },
        { "appointments", new ListAppointmentsQuery(5), "/api/Appointment", "agents=5" },
        { "timesheet day", new GetTimesheetQuery(0, null, "2026-01-01"), "/api/Timesheet/0", "agent_id=5" },
        { "new timesheet event", new UpsertTimesheetEventCommand(new TimesheetEventRequest(TicketId: 11)), "/api/TimesheetEvent", "\"agent_id\":5" },
    };

    [Theory]
    [MemberData(nameof(SignedInAgentDefaults))]
    public async Task Agent_scoped_tools_default_to_the_signed_in_agent(string name, object message, string path, string expected) {
        var handler = new StubHttpHandler {
            Responder = request => new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(request.RequestUri!.AbsolutePath == "/api/Agent/me" ? """{"id":5,"name":"Me"}""" : """[{"id":1}]""",
                    Encoding.UTF8, "application/json")
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        await InvokeHandlerAsync(message, fixture.Factory, fixture.ContextAccessor);

        var request = handler.LastRequest!;
        Assert.Equal(path, request.RequestUri!.AbsolutePath);
        if (expected.Contains('=', StringComparison.Ordinal)) {
            var (key, value) = (expected[..expected.IndexOf('=', StringComparison.Ordinal)], expected[(expected.IndexOf('=', StringComparison.Ordinal) + 1)..]);
            Assert.True(QueryHelpers.ParseQuery(request.RequestUri.Query).TryGetValue(key, out var actual), name);
            Assert.Equal(value, actual.ToString());
        } else {
            Assert.Contains(expected, handler.LastRequestBody ?? "", StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Timesheet_events_without_an_agent_ask_for_agent_id_when_the_caller_is_not_an_agent() {
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var ex = await Assert.ThrowsAsync<ToolInputException>(() =>
            InvokeHandlerAsync(new ListTimesheetEventsQuery(null, null, null), fixture.Factory, fixture.ContextAccessor));

        Assert.Contains("agent_id", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Surveys_are_filtered_by_ticket_newest_first_and_cut_to_the_limit() {
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent("""
                    [{"id":1,"ticket_id":11,"score":1},{"id":2,"ticket_id":12,"score":2},{"id":3,"ticket_id":11,"score":3},
                     {"id":4,"ticket_id":11,"score":4}]
                    """, Encoding.UTF8, "application/json")
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var result = (ListSurveysResult)(await InvokeHandlerAsync(new ListSurveysQuery(2, 11), fixture.Factory, fixture.ContextAccessor))!;

        Assert.Equal([4, 3], result.Rows.Select(r => r.GetProperty("id").GetInt32()));
        Assert.True(result.MoreAvailable);
        Assert.DoesNotContain("ticket_id", handler.LastRequest!.RequestUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Appointments_are_cut_to_the_limit_when_HaloPsa_ignores_paging_and_rechecked_by_agent() {
        var rows = string.Join(',', Enumerable.Range(1, 30).Select(i => $$"""{"id":{{i}},"agent_id":{{(i == 2 ? 8 : 7)}}}"""));
        var calls = 0;
        var handler = new StubHttpHandler {
            Responder = _ => {
                calls++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"[{rows}]", Encoding.UTF8, "application/json") };
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var result = (ListAppointmentsResult)(await InvokeHandlerAsync(new ListAppointmentsQuery(10, 7), fixture.Factory, fixture.ContextAccessor))!;

        Assert.Equal(9, result.Rows.Count);
        Assert.Equal(1, result.DroppedByRecheck);
        Assert.True(result.MoreAvailable);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("""{"id":1,"agent_id":7}""", true)]
    [InlineData("""{"id":1,"agent_id":8}""", false)]
    [InlineData("""{"id":1,"agent_id":8,"agents":[{"id":7}]}""", true)]
    [InlineData("""{"id":1,"agent_id":8,"agents":[7]}""", true)]
    [InlineData("""{"id":1}""", true)]
    public void Appointment_agent_recheck_counts_attendees(string row, bool kept) =>
        Assert.Equal(kept, ListAppointmentsHandler.ForAgent(JsonElement.Parse(row), 7));

    [Fact]
    public async Task Run_report_returns_the_rows_cut_to_the_limit_without_the_html() {
        var rows = string.Join(',', Enumerable.Range(1, 5).Select(i => $$"""{"n":{{i}}}"""));
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent($$$"""{"id":42,"name":"Open tickets","report":{"loaded":true,"rows":[{{{rows}}}],"table_html":"<table/>"}}""",
                    Encoding.UTF8, "application/json")
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var result = (RunReportResult)(await InvokeHandlerAsync(new RunReportQuery(42, 3), fixture.Factory, fixture.ContextAccessor))!;
        var text = HaloPsaMcpTools.RenderRows("rows", result, null);

        Assert.Equal("Open tickets", result.Name);
        Assert.Equal([1, 2, 3], result.Rows.Select(r => r.GetProperty("n").GetInt32()));
        Assert.True(result.MoreAvailable);
        Assert.DoesNotContain("table", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"report":{"loaded":false,"load_error":"Invalid column name 'x'."}}""", "HaloPSA couldn't run report 42: Invalid column name 'x'.")]
    [InlineData("""{"report":{"loaded":false}}""", "HaloPSA couldn't run report 42.")]
    [InlineData("""{"id":42}""", "HaloPSA returned report 42 without its data.")]
    public async Task Run_report_turns_a_report_HaloPsa_did_not_load_into_an_error(string response, string message) {
        var handler = new StubHttpHandler {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var ex = await Assert.ThrowsAsync<HaloPsaApiException>(() => InvokeHandlerAsync(new RunReportQuery(42), fixture.Factory, fixture.ContextAccessor));

        Assert.Equal(message, ex.Message);
    }

    [Fact]
    public void Every_HaloPsa_handler_is_covered_here_or_by_its_own_tests() {
        string[] testedElsewhere = ["ListTicketsQuery", "ExecuteQueryQuery", "UpdateTicketCommand", "ListProjectsQuery", "AddActionCommand"];
        var covered = Cases.Values.Select(c => c.Message.GetType().Name).Concat(testedElsewhere).ToHashSet();

        var handled = HandlerMethods().Select(m => m.GetParameters()[0].ParameterType.Name);

        Assert.DoesNotContain(handled, n => !covered.Contains(n));
    }

    private static IEnumerable<MethodInfo> HandlerMethods() =>
        typeof(HaloPsaClientFactory).Assembly.GetTypes()
            .Where(t => t.Namespace?.StartsWith("HaloPsaMcp.Modules.HaloPsa.Handlers", StringComparison.Ordinal) == true)
            .Select(t => t.GetMethod("Handle", BindingFlags.Public | BindingFlags.Static))
            .OfType<MethodInfo>();

    private static async Task<object?> InvokeHandlerAsync(object message, HaloPsaClientFactory factory, IHttpContextAccessor accessor) {
        var method = HandlerMethods().Single(m => m.GetParameters()[0].ParameterType == message.GetType());
        var task = (Task)method.Invoke(null, [message, factory, accessor, CancellationToken.None])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }
}
