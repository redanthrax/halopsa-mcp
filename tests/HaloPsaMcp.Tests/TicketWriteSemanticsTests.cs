using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class TicketWriteSemanticsTests {
    private sealed class FakeTicket {
        public int Status { get; set; }
        public int? StatusAfterPost { get; set; }
        public List<string> Calls { get; } = [];
        public List<string> Posts { get; } = [];
        public StubHttpHandler Handler { get; }

        public FakeTicket(int status) {
            Status = status;
            StubHttpHandler handler = null!;
            handler = new StubHttpHandler {
                Responder = req => {
                    Calls.Add($"{req.Method} {req.RequestUri!.AbsolutePath}");
                    if (req.Method == HttpMethod.Post) {
                        Posts.Add(handler.LastRequestBody!);
                        if (StatusAfterPost is { } after) {
                            Status = after;
                        }
                        return Json("""[{"id":901,"outcome":"Note"}]""");
                    }
                    return Json($$"""{"id":11,"status_id":{{Status}}}""");
                }
            };
            Handler = handler;
        }
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<(AddActionResult Result, JsonElement Posted)> AddAsync(FakeTicket halo, AddActionCommand command) {
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler);
        var result = await AddActionCommandHandler.Handle(command, fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        return (result, JsonElement.Parse(Assert.Single(halo.Posts))[0]);
    }

    [Fact]
    public async Task A_note_keeps_the_current_status_and_sends_no_email_by_default() {
        var halo = new FakeTicket(status: 2);

        var (result, posted) = await AddAsync(halo, new AddActionCommand(TicketId: 11, OutcomeId: 16, Note: "Checked logs"));

        Assert.False(posted.GetProperty("sendemail").GetBoolean());
        Assert.Equal(2, posted.GetProperty("new_status").GetInt32());
        Assert.True(posted.GetProperty("hiddenfromuser").GetBoolean());
        Assert.False(posted.TryGetProperty("dont_do_rules", out _));
        Assert.False(posted.TryGetProperty("emailto", out _));
        Assert.Equal(["GET /api/Tickets/11", "POST /api/Actions"], halo.Calls);
        Assert.True(result.StatusApplied);
    }

    [Fact]
    public async Task A_note_on_a_closed_ticket_keeps_it_closed() {
        var halo = new FakeTicket(status: 9);

        var (result, posted) = await AddAsync(halo, new AddActionCommand(TicketId: 11, OutcomeId: 16, Note: "Late note"));

        Assert.Equal(9, posted.GetProperty("new_status").GetInt32());
        var text = JsonElement.Parse(HaloPsaMcpTools.FormatAddActionResponse(result, 11));
        Assert.True(text.GetProperty("success").GetBoolean());
        Assert.Contains("stays closed", text.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "user@example.com")]
    public async Task Email_is_sent_only_when_asked_for(bool sendEmail, string? emailTo) {
        var halo = new FakeTicket(status: 2);

        var (result, posted) = await AddAsync(halo, new AddActionCommand(TicketId: 11, OutcomeId: 16, SendEmail: sendEmail, EmailTo: emailTo));

        Assert.True(posted.GetProperty("sendemail").GetBoolean());
        Assert.True(result.EmailRequested);
        Assert.Equal(emailTo is not null, posted.TryGetProperty("emailto", out _));
    }

    [Fact]
    public async Task A_status_change_is_read_back_and_confirmed() {
        var halo = new FakeTicket(status: 2) { StatusAfterPost = 9 };

        var (result, posted) = await AddAsync(halo, new AddActionCommand(TicketId: 11, OutcomeId: 4, NewStatusId: 9));

        Assert.Equal(9, posted.GetProperty("new_status").GetInt32());
        Assert.Equal(["GET /api/Tickets/11", "POST /api/Actions", "GET /api/Tickets/11"], halo.Calls);
        Assert.True(result.StatusApplied);
        Assert.Equal(2, result.StatusBefore);
        Assert.Equal(9, result.StatusAfter);
    }

    [Fact]
    public async Task A_status_the_workflow_drops_is_reported_instead_of_success() {
        var halo = new FakeTicket(status: 2);

        var (result, _) = await AddAsync(halo, new AddActionCommand(TicketId: 11, OutcomeId: 4, NewStatusId: 9));

        Assert.False(result.StatusApplied);
        var text = JsonElement.Parse(HaloPsaMcpTools.FormatAddActionResponse(result, 11));
        Assert.False(text.GetProperty("success").GetBoolean());
        Assert.False(text.GetProperty("status").GetProperty("applied").GetBoolean());
        Assert.Equal(2, text.GetProperty("status").GetProperty("after").GetInt32());
        Assert.Contains("workflow", text.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attachments_on_an_action_are_sent_as_data_uris() {
        var halo = new FakeTicket(status: 2);
        var upload = AttachmentData.ToUpload(new AttachmentInput("log.txt", Convert.ToBase64String("hello"u8.ToArray())), 1024);

        var (_, posted) = await AddAsync(halo, new AddActionCommand(TicketId: 11, OutcomeId: 16, Attachments: [upload]));

        var file = Assert.Single(posted.GetProperty("attachments").EnumerateArray());
        Assert.Equal("log.txt", file.GetProperty("filename").GetString());
        Assert.Equal("data:text/plain;base64,aGVsbG8=", file.GetProperty("data_base64").GetString());
    }

    [Fact]
    public async Task Create_ticket_sends_no_acknowledgement_or_rule_skip_and_reports_dropped_fields() {
        string? body = null;
        StubHttpHandler handler = null!;
        handler = new StubHttpHandler {
            Responder = _ => {
                body = handler.LastRequestBody;
                return Json("""[{"id":77,"summary":"Printer down","category_1":"","impact":3}]""");
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var result = await CreateTicketCommandHandler.Handle(
            new CreateTicketCommand(new CreateTicketRequest { Summary = "Printer down", Category = "Hardware", Impact = 3 }),
            fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        var ticket = JsonElement.Parse(body!)[0];
        Assert.False(ticket.GetProperty("sendack").GetBoolean());
        Assert.False(ticket.TryGetProperty("dont_do_rules", out _));
        Assert.False(ticket.TryGetProperty("client_id", out _));
        var dropped = Assert.Single(result.NotApplied);
        Assert.Equal("category_1", dropped.Field);
        var text = JsonElement.Parse(HaloPsaMcpTools.FormatCreateTicketResponse(result.Data, result.NotApplied));
        Assert.Equal(77, text.GetProperty("ticket_id").GetInt32());
        Assert.False(text.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task A_refused_ticket_points_at_the_ticket_type_fields() {
        var handler = new StubHttpHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.BadRequest) };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var ex = await Assert.ThrowsAsync<Modules.HaloPsa.Services.HaloPsaApiException>(() => CreateTicketCommandHandler.Handle(
            new CreateTicketCommand(new CreateTicketRequest { Summary = "x" }), fixture.Factory, fixture.ContextAccessor, CancellationToken.None));

        Assert.Contains("halopsa_get_ticket_type", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plain_text_note_keeps_its_line_breaks() {
        var halo = new FakeTicket(status: 2);

        var (_, posted) = await AddAsync(halo, new AddActionCommand(TicketId: 11, OutcomeId: 16,
            Note: "PROBLEM\r\nTransfer fails & retries\n\n- Port 449 open\n- Use <user> profile"));

        Assert.Equal("PROBLEM<br>\nTransfer fails &amp; retries<br>\n<br>\n- Port 449 open<br>\n- Use &lt;user&gt; profile",
            posted.GetProperty("note_html").GetString());
    }

    [Theory]
    [InlineData("<p>Checked</p>\n<p>logs</p>")]
    [InlineData("Line one<br>line two")]
    [InlineData("Fish &amp; chips\nnext")]
    [InlineData("Checked logs")]
    public async Task An_html_or_single_line_note_is_sent_unchanged(string note) {
        var halo = new FakeTicket(status: 2);

        var (_, posted) = await AddAsync(halo, new AddActionCommand(TicketId: 11, OutcomeId: 16, Note: note));

        Assert.Equal(note, posted.GetProperty("note_html").GetString());
    }
}
