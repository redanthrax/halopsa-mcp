using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Assets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Assets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class TypedReadTests {
    private static readonly AppConfig Config = new() {
        AuthBaseUrl = "http://localhost:3000",
        PublicBaseUrl = "http://localhost:3000",
        HaloPsa = new HaloPsaSettings { Url = "https://test.halopsa.com", ClientId = "test-client" }
    };

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Rows(string key, int count, int start = 1, Func<int, string>? extra = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object> {
            ["record_count"] = 1000,
            [key] = Enumerable.Range(start, count).Select(i => JsonElement.Parse($$"""{"id":{{i}}{{extra?.Invoke(i)}}}""")).ToArray()
        });

    [Fact]
    public async Task Paging_stops_on_the_first_short_page() {
        var pages = new List<string>();
        var handler = new StubHttpHandler {
            Responder = req => {
                var query = QueryHelpers.ParseQuery(req.RequestUri!.Query);
                pages.Add($"{query["page_no"]}/{query["page_size"]}/{query["pageinate"]}");
                return Json(query["page_no"] == "1" ? Rows("tickets", 100) : Rows("tickets", 30, 101));
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);

        var result = await HaloPsaPaging.FetchAsync(client, HaloPsaCacheTier.List, "/api/Tickets", new Dictionary<string, string>(), 250, [], CancellationToken.None);

        Assert.Equal(["1/100/true", "2/100/true"], pages);
        Assert.Equal(130, result.Rows.Count);
        Assert.False(result.MoreAvailable);
    }

    [Fact]
    public async Task Paging_stops_at_the_limit_and_says_more_rows_exist() {
        var calls = 0;
        var handler = new StubHttpHandler { Responder = _ => Json(Rows("users", 100, ++calls * 100)) };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);

        var result = await HaloPsaPaging.FetchAsync(client, HaloPsaCacheTier.List, "/api/Users", new Dictionary<string, string>(), 150, [], CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal(150, result.Rows.Count);
        Assert.True(result.MoreAvailable);
    }

    [Fact]
    public async Task Paging_stops_when_HaloPsa_ignores_it_and_sends_everything() {
        var calls = 0;
        var handler = new StubHttpHandler { Responder = _ => { calls++; return Json(Rows("assets", 150)); } };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);

        var result = await HaloPsaPaging.FetchAsync(client, HaloPsaCacheTier.List, "/api/Asset", new Dictionary<string, string>(), 500, [], CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal(150, result.Rows.Count);
    }

    [Fact]
    public async Task Ticket_rows_that_ignore_a_filter_are_dropped_and_counted() {
        var handler = new StubHttpHandler {
            Responder = _ => Json(Rows("tickets", 4, extra: i => $",\"client_id\":{(i % 2 == 0 ? 7 : 8)}"))
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var result = await ListTicketsQueryHandler.Handle(new ListTicketsQuery(Count: 25, ClientId: 7), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        Assert.Equal([2, 4], result.Rows.Select(r => r.GetProperty("id").GetInt32()));
        Assert.Equal(2, result.DroppedByRecheck);
        var rendered = JsonElement.Parse(HaloPsaMcpTools.RenderRows("tickets", result, HaloPsaMcpConstants.TicketSummaryFields));
        Assert.Equal(2, rendered.GetProperty("dropped_by_recheck").GetInt32());
    }

    [Fact]
    public async Task Assets_for_a_user_are_narrowed_by_name_and_confirmed_from_each_asset() {
        var requests = new List<string>();
        var handler = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                requests.Add(path + req.RequestUri.Query);
                return path switch {
                    "/api/Users/5" => Json("""{"id":5,"name":"Ann Lee"}"""),
                    "/api/Asset" => Json(Rows("assets", 3)),
                    "/api/Asset/2" => Json("""{"id":2,"users":[{"id":5}]}"""),
                    _ => Json("""{"id":0,"users":[{"id":6}]}""")
                };
            }
        };
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler);

        var result = await ListAssetsQueryHandler.Handle(new ListAssetsQuery(Count: 25, UserId: 5), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        Assert.Equal(2, Assert.Single(result.Rows).GetProperty("id").GetInt32());
        Assert.Equal(2, result.DroppedByRecheck);
        var list = requests.Single(r => r.StartsWith("/api/Asset?", StringComparison.Ordinal));
        Assert.Contains("username=Ann%20Lee", list, StringComparison.Ordinal);
        Assert.DoesNotContain("user_id", list, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lookups_and_ticket_types_are_cached_as_reference_data() {
        var calls = new List<string>();
        var handler = new StubHttpHandler {
            Responder = req => {
                calls.Add(req.RequestUri!.AbsolutePath + req.RequestUri.Query);
                return req.RequestUri.AbsolutePath switch {
                    "/api/Status" => Json("""[{"id":9,"name":"Closed","statusnochangehours":0,"secret_token":"x"}]"""),
                    "/api/Lookup" => Json("""[{"id":3,"name":"Single User","lookupid":12}]"""),
                    "/api/TicketType/4" => Json("""
                        {"id":4,"name":"Incident","allowall_category1":false,"allowed_category1":"Hardware",
                         "fields":[{"fieldid":27,"technew":3,"fieldinfo":{"name":"impact","label":"Impact"}},
                                   {"fieldid":50,"technew":1,"fieldinfo":{"name":"category2","label":"Category"}},
                                   {"fieldid":0,"groupid":8}]}
                        """),
                    "/api/FieldGroup/8" => Json("""{"id":8,"name":"Details","fields":[{"fieldid":90,"technew":3,"fieldinfo":{"id":90,"name":"CFNotes","custom":true}}]}"""),
                    _ => Json("[]")
                };
            }
        };
        using var cache = new HaloPsaReadCache(HaloPsaReadCacheTests.Options("reference"), NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(handler, readCache: cache);

        var statuses = JsonElement.Parse(await HaloPsaMcpTools.HalopsaListLookups(fixture.Factory, fixture.ContextAccessor, Config, "status"));
        await HaloPsaMcpTools.HalopsaListLookups(fixture.Factory, fixture.ContextAccessor, Config, "status");
        var impact = JsonElement.Parse(await HaloPsaMcpTools.HalopsaListLookups(fixture.Factory, fixture.ContextAccessor, Config, "impact"));
        var type = JsonElement.Parse(await HaloPsaMcpTools.HalopsaGetTicketType(fixture.Factory, fixture.ContextAccessor, Config, 4));
        await HaloPsaMcpTools.HalopsaGetTicketType(fixture.Factory, fixture.ContextAccessor, Config, 4);

        Assert.Equal(4, calls.Count);
        Assert.Contains("/api/Status?", calls[0], StringComparison.Ordinal);
        Assert.Contains("lookupid=12", calls[1], StringComparison.Ordinal);
        Assert.False(statuses.GetProperty("values")[0].TryGetProperty("secret_token", out _));
        Assert.Equal("Single User", impact.GetProperty("values")[0].GetProperty("name").GetString());
        var fields = type.GetProperty("fields").EnumerateArray().ToList();
        Assert.True(fields[0].GetProperty("mandatory_on_form").GetBoolean());
        Assert.Equal("impact", fields[0].GetProperty("parameter").GetString());
        Assert.Equal("category_1", fields[1].GetProperty("parameter").GetString());
        var groupField = type.GetProperty("field_groups")[0].GetProperty("fields")[0];
        Assert.True(groupField.GetProperty("mandatory_on_form").GetBoolean());
        Assert.StartsWith("custom_fields", groupField.GetProperty("parameter").GetString(), StringComparison.Ordinal);
        Assert.Equal("Hardware", type.GetProperty("category_restrictions").GetProperty("category_1").GetString());
    }

    [Fact]
    public async Task An_unknown_lookup_kind_is_refused() {
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(new StubHttpHandler());

        await Assert.ThrowsAsync<ToolInputException>(() =>
            HaloPsaMcpTools.HalopsaListLookups(fixture.Factory, fixture.ContextAccessor, Config, "colours"));
    }
}
