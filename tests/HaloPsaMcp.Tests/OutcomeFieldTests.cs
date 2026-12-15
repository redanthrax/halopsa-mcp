using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class OutcomeFieldTests {
    private const string ResolveOutcome = """
        {"id":4,"outcome":"Resolve","newstatus":9,"sendemail":true,"fields":[
          {"techaction":3,"fieldinfo":{"label":"Resolution Category","actions_field_name":"new_category2"}},
          {"techaction":3,"fieldinfo":{"label":"Charge Rate","actions_field_name":"actioncode"}},
          {"techaction":1,"fieldinfo":{"label":"Time","actions_field_name":"timetaken"}}]}
        """;

    private static readonly AppConfig Config = new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HaloPsa = new HaloPsaSettings { Url = "https://test.halopsa.com", ClientId = "test-client" }
    };

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Halo {
        public string Ticket { get; set; } = """{"id":11,"status_id":2}""";
        public HttpResponseMessage? PostResponse { get; set; }
        public List<string> Posts { get; } = [];
        public StubHttpHandler Handler { get; }

        public Halo() {
            StubHttpHandler handler = null!;
            handler = new StubHttpHandler {
                Responder = req => {
                    if (req.Method == HttpMethod.Post) {
                        Posts.Add(handler.LastRequestBody!);
                        return PostResponse ?? Json("""[{"id":901}]""");
                    }
                    return req.RequestUri!.AbsolutePath == "/api/Outcome/4" ? Json(ResolveOutcome) : Json(Ticket);
                }
            };
            Handler = handler;
        }
    }

    private static async Task<AddActionResult> AddAsync(Halo halo, AddActionCommand command) {
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler);
        return await AddActionCommandHandler.Handle(command, fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
    }

    private static Dictionary<string, JsonElement> Fields(string? json = null, params string?[] categories) =>
        ActionFieldInput.Parse(json is null ? null : JsonElement.Parse(json), categories, null, ["sendemail", "emailto*", "sendsms"]);

    [Fact]
    public async Task Form_mandatory_flags_do_not_block_an_action() {
        var halo = new Halo();

        await AddAsync(halo, new AddActionCommand(11, 4, NewStatusId: 9, Fields: Fields(null, null, "Hardware")));

        var posted = JsonElement.Parse(Assert.Single(halo.Posts))[0];
        Assert.Equal("Hardware", posted.GetProperty("new_category2").GetString());
        Assert.False(posted.TryGetProperty("actioncode", out _));
    }

    [Fact]
    public async Task Categories_and_fields_are_sent_as_action_fields() {
        var halo = new Halo();

        await AddAsync(halo, new AddActionCommand(11, 4, NewStatusId: 9, Fields: Fields("""{"actioncode":3}""", null, "Hardware>Printer")));

        var posted = JsonElement.Parse(Assert.Single(halo.Posts))[0];
        Assert.Equal("Hardware>Printer", posted.GetProperty("new_category2").GetString());
        Assert.Equal(3, posted.GetProperty("actioncode").GetInt32());
        Assert.False(posted.TryGetProperty("dont_do_rules", out _));
    }

    [Fact]
    public async Task Only_the_fields_passed_are_sent() {
        var halo = new Halo { Ticket = """{"id":11,"status_id":2,"category_2":"Software"}""" };

        await AddAsync(halo, new AddActionCommand(11, 4, NewStatusId: 9));

        var posted = JsonElement.Parse(Assert.Single(halo.Posts))[0];
        Assert.False(posted.TryGetProperty("new_category2", out _));
        Assert.False(posted.TryGetProperty("actioncode", out _));
    }

    [Fact]
    public async Task A_mandatory_refusal_from_HaloPsa_names_the_outcome_fields() {
        var halo = new Halo {
            PostResponse = Json("""{"ClassName":"System.Exception","Message":"Resolution Category is mandatory"}""", HttpStatusCode.BadRequest)
        };

        var ex = await Assert.ThrowsAsync<HaloPsaApiException>(() => AddAsync(halo,
            new AddActionCommand(11, 4, NewStatusId: 9, Fields: Fields("""{"actioncode":3}""", null, "x"))));

        Assert.StartsWith("POST /api/Actions failed (400): Resolution Category is mandatory", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Outcome 4 marks these as mandatory: Resolution Category (category_2), Charge Rate (fields.chargerate)", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"sendemail":true}""", "its own parameter")]
    [InlineData("""{"sendsms":true}""", "can't be set here")]
    [InlineData("""{"emailtocc":"a@b"}""", "can't be set here")]
    [InlineData("""{"dont_do_rules":true}""", "can't be set here")]
    [InlineData("""{"new_status":4}""", "its own parameter")]
    [InlineData("""[1]""", "JSON object")]
    public void Action_fields_that_bypass_the_write_semantics_are_refused(string json, string reason) {
        var ex = Assert.Throws<ToolInputException>(() => Fields(json));

        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Legacy_actioncode_is_mapped_to_chargerate_when_schema_uses_chargerate() {
        var baseData = ApiCatalogFixture.Build();
        var schemas = new Dictionary<string, HaloPsaMcp.Modules.HaloPsa.Catalog.ApiSchemaFields>(baseData.Schemas, StringComparer.OrdinalIgnoreCase) {
            ["Actions"] = new() {
                Name = "Actions",
                Fields = [new("chargerate", "integer")],
                Truncated = false
            }
        };
        var catalog = new HaloPsaMcp.Modules.HaloPsa.Catalog.ApiCatalog(baseData with { Schemas = schemas });

        var parsed = ActionFieldInput.Parse(JsonElement.Parse("""{"actioncode":3}"""), [], catalog, []);
        Assert.False(parsed.ContainsKey("actioncode"));
        Assert.Equal(3, parsed["chargerate"].GetInt32());
        Assert.Equal("fields.chargerate", OutcomeFields.Parameter("actioncode"));
        Assert.Equal("note", OutcomeFields.Parameter("notehtml"));
    }

    [Fact]
    public void Unknown_action_fields_get_suggestions_from_the_catalog() {
        var ex = Assert.Throws<ToolInputException>(() => ActionFieldInput.Parse(
            JsonElement.Parse("""{"actoincode":3}"""), [], ApiCatalogFixture.Catalog(), []));

        Assert.Contains("isn't an action field", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_outcome_lists_fields_with_parameters_and_defaults() {
        var halo = new Halo();
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler);

        var outcome = JsonElement.Parse(await HaloPsaMcpTools.HalopsaGetOutcome(fixture.Factory, fixture.ContextAccessor, Config, 4));

        Assert.Equal(9, outcome.GetProperty("default_status_id").GetInt32());
        Assert.True(outcome.GetProperty("sendemail").GetBoolean());
        var fields = outcome.GetProperty("fields").EnumerateArray().ToList();
        Assert.Equal("category_2", fields[0].GetProperty("parameter").GetString());
        Assert.True(fields[1].GetProperty("mandatory_on_form").GetBoolean());
        Assert.Equal("time_taken", fields[2].GetProperty("parameter").GetString());
        Assert.False(fields[2].GetProperty("mandatory_on_form").GetBoolean());
    }
}
