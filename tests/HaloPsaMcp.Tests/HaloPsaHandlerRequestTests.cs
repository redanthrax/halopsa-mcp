using System.Net;
using System.Reflection;
using System.Text;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Commands.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Agents;
using HaloPsaMcp.Modules.HaloPsa.Queries.Appointments;
using HaloPsaMcp.Modules.HaloPsa.Queries.Assets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Clients;
using HaloPsaMcp.Modules.HaloPsa.Queries.Contracts;
using HaloPsaMcp.Modules.HaloPsa.Queries.KnowledgeBase;
using HaloPsaMcp.Modules.HaloPsa.Queries.Outcomes;
using HaloPsaMcp.Modules.HaloPsa.Queries.Projects;
using HaloPsaMcp.Modules.HaloPsa.Queries.Reports;
using HaloPsaMcp.Modules.HaloPsa.Queries.Sites;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Timesheets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Users;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class HaloPsaHandlerRequestTests {
    private sealed record Case(object Message, string Method, string Path, string[] Query, string[] Body, string Response = """[{"id":1}]""");

    private static readonly Dictionary<string, Case> Cases = new() {
        ["agents"] = new(new ListAgentsQuery(5, "bob"), "GET", "/api/Agent", ["count=5", "search=bob"], []),
        ["agents count cap"] = new(new ListAgentsQuery(500), "GET", "/api/Agent", ["count=100"], []),
        ["appointments"] = new(new ListAppointmentsQuery(5, 7, "2026-01-01", "2026-01-02"), "GET", "/api/Appointment",
            ["count=5", "agent_id=7", "start_date=2026-01-01", "end_date=2026-01-02"], []),
        ["asset"] = new(new GetAssetQuery(42), "GET", "/api/Asset/42", [], []),
        ["assets"] = new(new ListAssetsQuery(5, 9, "laptop"), "GET", "/api/Asset", ["count=5", "client_id=9", "search=laptop"], []),
        ["client"] = new(new GetClientQuery(42), "GET", "/api/Client/42", [], []),
        ["clients"] = new(new ListClientsQuery(5, "acme"), "GET", "/api/Client", ["count=5", "search=acme"], []),
        ["contracts"] = new(new ListContractsQuery(5, 9, "msa"), "GET", "/api/ClientContract", ["count=5", "client_id=9", "search=msa"], []),
        ["kb article"] = new(new GetKbArticleQuery(42), "GET", "/api/KBArticle/42", [], []),
        ["kb articles"] = new(new ListKbArticlesQuery(5, "vpn"), "GET", "/api/KBArticle", ["count=5", "search=vpn"], []),
        ["outcomes"] = new(new GetOutcomesQuery(), "GET", "/api/Outcome", [], []),
        ["opportunities"] = new(new ListOpportunitiesQuery(5, 9, "renewal"), "GET", "/api/Opportunities",
            ["count=5", "client_id=9", "search=renewal"], []),
        ["report definition"] = new(new GetReportDefinitionQuery(42), "GET", "/api/Report/42", [], []),
        ["reports"] = new(new ListReportsQuery(5), "GET", "/api/Report", ["count=5"], []),
        ["surveys"] = new(new ListSurveysQuery(5, 11), "GET", "/api/CustomerSatisfaction", ["count=5", "ticket_id=11"], []),
        ["run report"] = new(new RunReportQuery(42), "POST", "/api/Report/run", [], ["\"id\":42"]),
        ["sites"] = new(new ListSitesQuery(9, 5), "GET", "/api/Site", ["client_id=9", "count=5"], []),
        ["users"] = new(new ListUsersQuery(5, 9, "ann"), "GET", "/api/Users", ["count=5", "client_id=9", "search=ann"], []),
        ["ticket"] = new(new GetTicketQuery(42), "GET", "/api/Tickets/42", [], []),
        ["actions"] = new(new ListActionsQuery(11, 5), "GET", "/api/Actions", ["ticket_id=11", "count=5"], []),
        ["request types"] = new(new ListRequestTypesQuery(VisibleOnly: true), "GET", "/api/RequestType", ["visible_only=true"], []),
        ["statuses"] = new(new ListStatusesQuery(1), "GET", "/api/Status", ["type=1"], []),
        ["timesheet"] = new(new GetTimesheetQuery(42, 7, "2026-01-01"), "GET", "/api/Timesheet/42", ["agent_id=7", "date=2026-01-01"], []),
        ["timesheet events"] = new(new ListTimesheetEventsQuery("2026-01-01", "2026-01-02", 7), "GET", "/api/TimesheetEvent",
            ["start_date=2026-01-01", "end_date=2026-01-02", "agent_id=7"], []),
        ["delete timesheet event"] = new(new DeleteTimesheetEventCommand(42), "DELETE", "/api/TimesheetEvent/42", [], []),
        ["create ticket"] = new(new CreateTicketCommand(new CreateTicketRequest { Summary = "Printer down", ClientId = 9, Category = "Tool Stack", Impact = 3 }),
            "POST", "/api/Tickets", [], ["[{", "\"Summary\":\"Printer down\"", "\"client_id\":9", "\"category_1\":\"Tool Stack\"", "\"impact\":3"]),
        ["add action"] = new(new AddActionCommand(new AddActionRequest(TicketId: 11, OutcomeId: 3, Note: "done")),
            "POST", "/api/Actions", [], ["\"ticket_id\":11", "\"outcome_id\":3", "\"note_html\":\"done\""]),
        ["create timesheet"] = new(new CreateTimesheetCommand(7, "2026-01-01", null, null, 480),
            "POST", "/api/Timesheet", ["utcoffset=480"], ["\"agent_id\":7", "\"date\":\"2026-01-01\""]),
        ["upsert timesheet event"] = new(new UpsertTimesheetEventCommand(new TimesheetEventRequest(TicketId: 11, TimeTaken: 0.5)),
            "POST", "/api/TimesheetEvent", [], ["\"ticket_id\":11", "\"timetaken\":0.5"]),
        ["update timesheet"] = new(new UpdateTimesheetCommand(42, 480, "2026-01-01T08:00:00Z", null, false, true, false, false),
            "POST", "/api/Timesheet", [], ["\"start_time\":\"2026-01-01T08:00:00Z\"", "\"_approve\":true"],
            Response: """{"id":42,"agent_id":7}"""),
        ["api call"] = new(new ApiCallQuery("/api/Agent", "GET"), "GET", "/api/Agent", [], []),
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
    public void Every_HaloPsa_handler_is_covered_here_or_by_its_own_tests() {
        string[] testedElsewhere = ["ListTicketsQuery", "ExecuteQueryQuery", "UpdateTicketCommand", "ListProjectsQuery"];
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
