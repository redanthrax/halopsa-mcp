using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Endpoints;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

internal sealed record HaloCall(string Method, string Path, IReadOnlyDictionary<string, string> Query, string? Body);

/// <summary>A fake HaloPSA that answers by "METHOD /path" and records every call.</summary>
internal sealed class FakeHaloApi {
    private readonly ConcurrentQueue<HaloCall> _calls = new();

    public FakeHaloApi() {
        Handler = new StubHttpHandler {
            Responder = req => {
                var path = req.RequestUri!.AbsolutePath;
                var query = QueryHelpers.ParseQuery(req.RequestUri.Query).ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
                _calls.Enqueue(new HaloCall(req.Method.Method, path, query, Handler!.LastRequestBody));
                var body = Responses.TryGetValue(req.Method.Method + " " + path, out var configured) ? configured : """{"id":42}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        };
    }

    public StubHttpHandler Handler { get; }

    public Dictionary<string, string> Responses { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<HaloCall> Calls => [.. _calls];

    public int Count(string method, string path) => Calls.Count(c => c.Method == method && c.Path == path);
}

internal sealed class RawApiHarness : IAsyncDisposable {
    private readonly HaloPsaTestHelpers.Fixture _fixture;

    private RawApiHarness(HaloPsaTestHelpers.Fixture fixture, FakeHaloApi halo, ApiCatalogService catalogs, ApiRawAccess api,
        ManualTimeProvider clock, RecordingLoggerFactory logs, HaloPsaClient client) {
        _fixture = fixture;
        Halo = halo;
        Catalogs = catalogs;
        Api = api;
        Clock = clock;
        Logs = logs;
        Client = client;
    }

    public FakeHaloApi Halo { get; }
    public ApiCatalogService Catalogs { get; }
    public ApiRawAccess Api { get; }
    public ManualTimeProvider Clock { get; }
    public RecordingLoggerFactory Logs { get; }
    public HaloPsaClient Client { get; }
    public HaloPsaTestHelpers.Fixture Fixture => _fixture;

    public static ApiPolicyOptions Options(params (string Key, string Value)[] values) =>
        ApiPolicyOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build());

    public static async Task<RawApiHarness> CreateAsync(
        ApiPolicyOptions? options = null, HaloPsaReadCache? cache = null, bool loadCatalog = true, ApiCatalog? catalog = null) {
        var halo = new FakeHaloApi();
        var logs = new RecordingLoggerFactory();
        var clock = new ManualTimeProvider();
        var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, logs, cache);
        var catalogs = new ApiCatalogService();
        if (loadCatalog) {
            catalogs.SetLoaded(catalog ?? ApiCatalogFixture.Catalog(), "file", null, clock.GetUtcNow(), clock.GetUtcNow());
        }
        var tokens = new ApiConfirmationTokens(
            DataProtectionProvider.Create("HaloPsaMcp.Tests.RawApi"), new MemoryApiConfirmationReplayStore(clock), clock);
        var api = new ApiRawAccess(catalogs, ApiCatalogFixture.Overlay, new ApiPolicy(options ?? new ApiPolicyOptions()),
            new TokenApiWriteConfirmer(tokens), logs.CreateLogger<ApiRawAccess>());
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);
        return new RawApiHarness(fixture, halo, catalogs, api, clock, logs, client);
    }

    public async Task<HaloPsaClient> OtherSessionClientAsync() =>
        await _fixture.Factory.CreateClientOrThrowAsync(await _fixture.SignInAsync("halo_access_other"));

    public async Task<JsonElement> GetAsync(string endpoint, string? query = null, int? page = null, int? pageSize = null, HaloPsaClient? client = null) =>
        JsonElement.Parse(await Api.GetAsync(client ?? Client, endpoint, Query(query), page, pageSize, CancellationToken.None));

    private static JsonElement? Query(string? query) =>
        query is null ? null : query.StartsWith('{') ? JsonElement.Parse(query) : JsonSerializer.SerializeToElement(query);

    public async Task<JsonElement> InvokeAsync(
        string endpoint, string method = "POST", string? body = null, bool? confirm = null, string? token = null, HaloPsaClient? client = null) =>
        JsonElement.Parse(await Api.InvokeAsync(client ?? Client, endpoint, method, body is null ? null : JsonElement.Parse(body),
            confirm, token, CancellationToken.None));

    public IEnumerable<string> ApiLogLines => Logs.Entries.Where(e => e.Category.EndsWith(nameof(ApiRawAccess), StringComparison.Ordinal)).Select(e => e.Message);

    public ValueTask DisposeAsync() => _fixture.DisposeAsync();
}

public sealed class ApiRawAccessSearchTests {
    [Fact]
    public async Task Search_returns_ranked_hits_with_tier_policy_and_tool() {
        await using var h = await RawApiHarness.CreateAsync();

        var result = JsonElement.Parse(h.Api.Search("void invoice", null, null, null));

        var hit = result.GetProperty("hits")[0];
        Assert.Equal("POST /Invoice/{id}/void", hit.GetProperty("op").GetString());
        Assert.Equal("side-effect", hit.GetProperty("tier").GetString());
        Assert.Equal("needs confirmation", hit.GetProperty("policy").GetString());
        Assert.Equal("halopsa_api_invoke", hit.GetProperty("tool").GetString());
        Assert.Contains("halopsa_api_describe", result.GetProperty("next_step").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_marks_blocked_and_off_by_default_operations_as_denied() {
        await using var h = await RawApiHarness.CreateAsync();

        var keyVault = JsonElement.Parse(h.Api.Search("keyvault", null, null, null)).GetProperty("hits")[0];
        var control = JsonElement.Parse(h.Api.Search("control", null, "POST", null)).GetProperty("hits")[0];

        Assert.StartsWith("denied: blocked", keyVault.GetProperty("policy").GetString(), StringComparison.Ordinal);
        Assert.Equal("POST /Control", control.GetProperty("op").GetString());
        Assert.Contains("HALOPSA_API_ALLOW_ADMIN", control.GetProperty("policy").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_filters_by_area_alias_method_and_tier() {
        await using var h = await RawApiHarness.CreateAsync();

        var byAlias = JsonElement.Parse(h.Api.Search("list", "faults", "GET", null)).GetProperty("hits").EnumerateArray().ToList();
        var reads = JsonElement.Parse(h.Api.Search("tickets", null, null, "read")).GetProperty("hits").EnumerateArray().ToList();

        Assert.NotEmpty(byAlias);
        Assert.All(byAlias, hit => Assert.StartsWith("GET /Tickets", hit.GetProperty("op").GetString(), StringComparison.Ordinal));
        Assert.NotEmpty(reads);
        Assert.All(reads, hit => Assert.Equal("read", hit.GetProperty("tier").GetString()));
        Assert.Throws<ToolInputException>(() => h.Api.Search("tickets", null, null, "spicy"));
        Assert.Throws<ToolInputException>(() => h.Api.Search("tickets", null, "PUT", null));
        Assert.Throws<ToolInputException>(() => h.Api.Search(" ", null, null, null));
    }

    [Fact]
    public async Task Search_without_hits_suggests_areas() {
        await using var h = await RawApiHarness.CreateAsync();

        var result = JsonElement.Parse(h.Api.Search("zzzqqq", null, null, null));

        Assert.Equal(0, result.GetProperty("hits").GetArrayLength());
        Assert.Contains("Tickets", result.GetProperty("hint").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Describe_shows_parameters_paging_and_body_fields() {
        await using var h = await RawApiHarness.CreateAsync();

        var list = JsonElement.Parse(h.Api.Describe("GET /Tickets", null));
        var create = JsonElement.Parse(h.Api.Describe("POST /Tickets", null));

        Assert.Contains("pageinate", list.GetProperty("paging").GetString(), StringComparison.Ordinal);
        Assert.Equal("tickets", list.GetProperty("wrapper_key").GetString());
        Assert.Contains(list.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "page_size");
        var body = create.GetProperty("body");
        Assert.StartsWith("array of objects", body.GetProperty("kind").GetString(), StringComparison.Ordinal);
        Assert.Equal("Faults", body.GetProperty("schema").GetString());
        Assert.Equal("string", body.GetProperty("fields").GetProperty("summary").GetString());
        Assert.Equal("write", create.GetProperty("tier").GetString());
        Assert.Equal("allowed", create.GetProperty("policy").GetString());
    }

    [Fact]
    public async Task Describe_trims_large_schemas_and_filters_by_substring() {
        await using var h = await RawApiHarness.CreateAsync();

        var wide = JsonElement.Parse(h.Api.Describe("POST /Wide", null)).GetProperty("body");
        var filtered = JsonElement.Parse(h.Api.Describe("POST /Wide", "f00")).GetProperty("body");

        Assert.Equal(ApiCatalog.DefaultDescribeLimit, wide.GetProperty("fields").EnumerateObject().Count());
        Assert.Contains("Showing 40 of 62 fields", wide.GetProperty("fields_note").GetString(), StringComparison.Ordinal);
        Assert.Equal(9, filtered.GetProperty("fields").EnumerateObject().Count());
        Assert.StartsWith("9 of 62 fields contain 'f00'", filtered.GetProperty("fields_note").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Describe_resolves_concrete_paths_and_explains_ambiguity() {
        await using var h = await RawApiHarness.CreateAsync();

        Assert.Equal("GET /Tickets/{id}", JsonElement.Parse(h.Api.Describe("GET /api/Tickets/5", null)).GetProperty("op").GetString());
        var ambiguous = Assert.Throws<ToolInputException>(() => h.Api.Describe("/api/Tickets/5", null));
        Assert.Contains("GET /Tickets/{id}, DELETE /Tickets/{id}", ambiguous.Message, StringComparison.Ordinal);
        var missing = Assert.Throws<ToolInputException>(() => h.Api.Describe("GET /Nope", null));
        Assert.Contains("halopsa_api_search", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_tool_explains_an_unavailable_catalog() {
        await using var h = await RawApiHarness.CreateAsync(loadCatalog: false);

        var loading = Assert.Throws<ToolInputException>(() => h.Api.Search("tickets", null, null, null));
        Assert.Contains("still loading", loading.Message, StringComparison.Ordinal);

        h.Catalogs.SetFailed("spec fetch returned 503");
        var failed = await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/Tickets"));
        Assert.Contains("couldn't be loaded", failed.Message, StringComparison.Ordinal);
        Assert.Contains("spec fetch returned 503", failed.Message, StringComparison.Ordinal);

        h.Catalogs.SetDisabled();
        var disabled = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync("/api/Tickets", body: """{"summary":"x"}"""));
        Assert.Contains("HALOPSA_API_CATALOG=off", disabled.Message, StringComparison.Ordinal);
        Assert.Contains("turned off", Assert.Throws<ToolInputException>(() => h.Api.Describe("GET /Tickets", null)).Message, StringComparison.Ordinal);
        Assert.Empty(h.Halo.Calls);
    }
}

public sealed class ApiRawAccessGetTests {
    private static HaloPsaReadCache Cache(string tiers) => new(HaloPsaReadCacheTests.Options(tiers), NullLoggerFactory.Instance);

    [Theory]
    [InlineData("list", "/api/Tickets", 1)]
    [InlineData("list", "/api/Tickets/5", 2)]
    [InlineData("list", "/api/Status", 2)]
    [InlineData("entity", "/api/Tickets/5", 1)]
    [InlineData("entity", "/api/Tickets", 2)]
    [InlineData("reference", "/api/Status", 1)]
    [InlineData("reference", "/api/Tickets/5", 2)]
    public async Task Reads_cache_in_the_tier_that_fits_the_path(string tiers, string endpoint, int expectedCalls) {
        using var cache = Cache(tiers);
        await using var h = await RawApiHarness.CreateAsync(cache: cache);

        await h.GetAsync(endpoint);
        await h.GetAsync(endpoint);

        Assert.Equal(expectedCalls, h.Halo.Calls.Count);
    }

    [Fact]
    public async Task Read_sensitive_reads_are_never_cached() {
        using var cache = Cache("reference,entity,list,sql");
        await using var h = await RawApiHarness.CreateAsync(cache: cache);

        var first = await h.GetAsync("/api/Control");
        await h.GetAsync("/api/Control");

        Assert.Equal("read-sensitive", first.GetProperty("tier").GetString());
        Assert.Equal(2, h.Halo.Count("GET", "/api/Control"));
    }

    [Fact]
    public async Task Secret_like_fields_are_redacted_at_any_depth() {
        await using var h = await RawApiHarness.CreateAsync();
        h.Halo.Responses["GET /api/Control"] = """
            {"id":1,"name":"main","client_secret":"abc-secret-value",
             "nested":{"items":[{"Password":"hunter2","ApiKey":"k-123","token_expiry":null,"has_password":true,"note":""}],
                       "connection string":"Server=db;Password=x","private_key":{"pem":"-----BEGIN"}}}
            """;

        var result = await h.GetAsync("/api/Control");
        var text = result.GetRawText();

        Assert.Equal(5, result.GetProperty("redacted_fields").GetInt32());
        var item = result.GetProperty("data").GetProperty("nested").GetProperty("items")[0];
        Assert.Equal(ApiRedactor.Mask, item.GetProperty("Password").GetString());
        Assert.Equal(ApiRedactor.Mask, item.GetProperty("ApiKey").GetString());
        Assert.True(item.GetProperty("has_password").GetBoolean());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("token_expiry").ValueKind);
        Assert.Equal("main", result.GetProperty("data").GetProperty("name").GetString());
        Assert.DoesNotContain("abc-secret-value", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BEGIN", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pageinate_endpoints_get_pageinate_paging_with_a_capped_page_size() {
        await using var h = await RawApiHarness.CreateAsync();

        await h.GetAsync("/api/Tickets", """{"client_id":3,"open_only":true}""", page: 2, pageSize: 500);
        var paged = h.Halo.Calls[^1];
        await h.GetAsync("/api/Tickets?search=printer", "count=5");
        var plain = h.Halo.Calls[^1];

        Assert.Equal("true", paged.Query["pageinate"]);
        Assert.Equal("2", paged.Query["page_no"]);
        Assert.Equal("100", paged.Query["page_size"]);
        Assert.Equal("3", paged.Query["client_id"]);
        Assert.Equal("true", paged.Query["open_only"]);
        Assert.False(plain.Query.ContainsKey("pageinate"));
        Assert.Equal("printer", plain.Query["search"]);
        Assert.Equal("5", plain.Query["count"]);
    }

    [Fact]
    public async Task Paging_on_an_endpoint_without_it_and_a_tenant_override_are_refused() {
        await using var h = await RawApiHarness.CreateAsync();

        await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/Control", page: 1));
        await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/Tickets", """{"tenant":"other"}"""));
        await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/Tickets", """{"client_id":{"id":1}}"""));
        Assert.Empty(h.Halo.Calls);
    }

    [Fact]
    public async Task Unknown_paths_and_unsafe_endpoints_are_refused_before_HaloPsa() {
        await using var h = await RawApiHarness.CreateAsync();

        var unknown = await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/Nothing"));
        Assert.Contains("halopsa_api_search", unknown.Message, StringComparison.Ordinal);
        var postOnly = await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/Invoice/7/void"));
        Assert.Contains("POST /Invoice/{id}/void", postOnly.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/../Tickets"));
        await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("https://evil.example/api/Tickets"));
        Assert.Empty(h.Halo.Calls);
    }

    [Fact]
    public async Task Large_responses_are_trimmed_with_a_note() {
        await using var h = await RawApiHarness.CreateAsync();
        var rows = Enumerable.Range(1, 5000).Select(i => new { id = i, summary = new string('x', 80) + i });
        h.Halo.Responses["GET /api/Tickets"] = JsonSerializer.Serialize(new { record_count = 5000, tickets = rows });

        var text = await h.Api.GetAsync(h.Client, "/api/Tickets", null, null, null, CancellationToken.None);

        Assert.True(text.Length <= ApiOutputLimiter.MaxChars, $"output was {text.Length} characters");
        var result = JsonElement.Parse(text);
        Assert.StartsWith("Showing ", result.GetProperty("truncated").GetString(), StringComparison.Ordinal);
        Assert.Contains("of 5000 records", result.GetProperty("truncated").GetString(), StringComparison.Ordinal);
        Assert.InRange(result.GetProperty("data").GetProperty("tickets").GetArrayLength(), 100, 4999);
    }

    [Fact]
    public async Task A_huge_single_value_is_cut_rather_than_returned_whole() {
        await using var h = await RawApiHarness.CreateAsync();
        h.Halo.Responses["GET /api/Control"] = JsonSerializer.Serialize(new { id = 1, blob = new string('y', 400_000) });

        var text = await h.Api.GetAsync(h.Client, "/api/Control", null, null, null, CancellationToken.None);

        Assert.True(text.Length <= ApiOutputLimiter.MaxChars);
        Assert.Contains("cut", JsonElement.Parse(text).GetProperty("truncated").GetString(), StringComparison.Ordinal);
    }
}

public sealed class ApiRawAccessInvokeTests {
    [Fact]
    public async Task A_single_object_is_wrapped_when_the_operation_takes_an_array() {
        await using var h = await RawApiHarness.CreateAsync();

        var result = await h.InvokeAsync("/api/Tickets", body: """{"summary":"Printer down","client_id":"12"}""");

        Assert.True(result.GetProperty("executed").GetBoolean());
        var sent = JsonElement.Parse(h.Halo.Calls.Single(c => c.Method == "POST").Body!);
        Assert.Equal(JsonValueKind.Array, sent.ValueKind);
        Assert.Equal("Printer down", sent[0].GetProperty("summary").GetString());
    }

    [Theory]
    [InlineData("""{"sumary":"x"}""", "unknown property 'sumary' (did you mean 'summary'?)")]
    [InlineData("""{"detail":"x"}""", "did you mean 'details'")]
    [InlineData("""{"zzz_nothing_like_it":"x"}""", "unknown property 'zzz_nothing_like_it'")]
    [InlineData("""{"client_id":"abc"}""", "'client_id' should be an integer, not a string")]
    [InlineData("""{"summary":{"a":1}}""", "'summary' should be a string, not an object")]
    [InlineData("""{"customfields":"x"}""", "'customfields' should be an array, not a string")]
    [InlineData("""{"user":5}""", "'user' should be an object, not a number")]
    [InlineData("""{"sendack":"maybe"}""", "'sendack' should be a boolean, not a string")]
    [InlineData("""[{"summary":"a"},{"sumary":"b"}]""", "item 1: unknown property 'sumary'")]
    [InlineData("""[{"summary":"a"},5]""", "item 1 isn't")]
    [InlineData("""[]""", "body array is empty")]
    [InlineData("""{"summary":"x","customfields":[{"id":1,"sqlquery":"DELETE FROM FAULTS"}]}""", "SQL in body rejected by guard")]
    public async Task Bodies_are_validated_against_the_catalog(string body, string expected) {
        await using var h = await RawApiHarness.CreateAsync();

        var ex = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync("/api/Tickets", body: body));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Empty(h.Halo.Calls);
    }

    [Theory]
    [InlineData("/api/Tickets", "POST", null, "needs a body")]
    [InlineData("/api/Tickets/View", "POST", """{"a":1}""", "takes no request body")]
    [InlineData("/api/Control", "POST", """[{"setting":"x"}]""", "expects a single JSON object")]
    [InlineData("/api/Nothing", "POST", """{"a":1}""", "No POST operation matches /api/Nothing")]
    [InlineData("/api/Tickets/5", "POST", """{"a":1}""", "That path supports: GET /Tickets/{id}, DELETE /Tickets/{id}")]
    [InlineData("/api/Tickets", "PUT", """{"summary":"x"}""", "HaloPSA's API has no PUT")]
    [InlineData("/api/Tickets", "GET", null, "method must be POST or DELETE")]
    [InlineData("/api/Report", "POST", """[{"sql":"SELECT 1"}]""", "POST to /api/Report is not allowed")]
    public async Task Requests_that_do_not_fit_an_operation_are_refused(string endpoint, string method, string? body, string expected) {
        await using var h = await RawApiHarness.CreateAsync(RawApiHarness.Options((ApiPolicyOptions.AllowAdminEnv, "true")));

        var ex = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync(endpoint, method, body));

        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.Empty(h.Halo.Calls);
    }

    [Fact]
    public async Task A_delete_with_a_body_is_refused() {
        await using var h = await RawApiHarness.CreateAsync(RawApiHarness.Options((ApiPolicyOptions.AllowDeleteEnv, "true")));

        var ex = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync("/api/Tickets/5", "DELETE", """{"id":5}"""));

        Assert.Contains("DELETE takes no body", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Body_may_arrive_as_a_json_string() {
        await using var h = await RawApiHarness.CreateAsync();

        var result = JsonElement.Parse(await h.Api.InvokeAsync(h.Client, "/api/Tickets", "post",
            JsonElement.Parse("\"{\\\"summary\\\":\\\"x\\\"}\""), null, null, CancellationToken.None));

        Assert.True(result.GetProperty("executed").GetBoolean());
        await Assert.ThrowsAsync<ToolInputException>(() => h.Api.InvokeAsync(h.Client, "/api/Tickets", "POST",
            JsonElement.Parse("\"{not json\""), null, null, CancellationToken.None));
    }

    [Fact]
    public async Task Writes_evict_cached_reads_of_their_resource() {
        using var cache = new HaloPsaReadCache(HaloPsaReadCacheTests.Options(), NullLoggerFactory.Instance);
        await using var h = await RawApiHarness.CreateAsync(cache: cache);

        await ListTicketsQueryHandler.Handle(new ListTicketsQuery(5), h.Fixture.Factory, h.Fixture.ContextAccessor, CancellationToken.None);
        await ListTicketsQueryHandler.Handle(new ListTicketsQuery(5), h.Fixture.Factory, h.Fixture.ContextAccessor, CancellationToken.None);
        await h.InvokeAsync("/api/Tickets", body: """{"summary":"x"}""");
        await ListTicketsQueryHandler.Handle(new ListTicketsQuery(5), h.Fixture.Factory, h.Fixture.ContextAccessor, CancellationToken.None);

        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets"));
    }
}

public sealed class ApiWritePolicyTests {
    [Theory]
    [InlineData("GET", "/api/Tickets", null, "read", "executed")]
    [InlineData("GET", "/api/Control", null, "read-sensitive", "executed")]
    [InlineData("POST", "/api/Tickets", """{"summary":"x"}""", "write", "executed")]
    [InlineData("POST", "/api/Invoice/7/void", null, "side-effect", "dry_run")]
    [InlineData("POST", "/api/Control", """{"setting":"x"}""", "admin", "HALOPSA_API_ALLOW_ADMIN")]
    [InlineData("DELETE", "/api/Tickets/5", null, "destructive", "HALOPSA_API_ALLOW_DELETE")]
    [InlineData("GET", "/api/KeyVault", null, "blocked", "blocked: key vault")]
    [InlineData("GET", "/api/Application", null, "blocked", "blocked: API application management")]
    [InlineData("POST", "/api/Application", null, "blocked", "blocked: API application management")]
    [InlineData("POST", "/api/Webhook", """{"name":"x"}""", "admin", "HALOPSA_API_ALLOW_ADMIN")]
    public async Task Each_tier_has_its_default_behaviour(string method, string endpoint, string? body, string tier, string expected) {
        await using var h = await RawApiHarness.CreateAsync();

        var outcome = await Outcome(h, method, endpoint, body);

        Assert.Contains(expected, outcome, StringComparison.Ordinal);
        if (expected is "executed" or "dry_run") {
            Assert.Contains("\"tier\":\"" + tier + "\"", outcome, StringComparison.Ordinal);
        } else {
            Assert.Contains($"({tier})", outcome, StringComparison.Ordinal);
            Assert.DoesNotContain(h.Halo.Calls, c => c.Path == endpoint.Split('?')[0]);
        }
        Assert.Equal(expected == "executed" ? 1 : 0, h.Halo.Count(method, endpoint));
    }

    private static async Task<string> Outcome(RawApiHarness h, string method, string endpoint, string? body) {
        try {
            var result = method == "GET" ? await h.GetAsync(endpoint) : await h.InvokeAsync(endpoint, method, body);
            var kind = result.TryGetProperty("dry_run", out _) ? "dry_run" : "executed";
            return kind + " " + JsonSerializer.Serialize(new { tier = result.GetProperty("tier").GetString() });
        } catch (ToolInputException ex) {
            return ex.Message;
        }
    }

    [Theory]
    [InlineData("""{"ticket_id":5,"note":"x","sendemail":true}""", "sendemail")]
    [InlineData("""{"ticket_id":5,"note":"x","sendsms":1}""", "sendsms")]
    [InlineData("""{"ticket_id":5,"note":"x","send_survey":"true"}""", "send_survey")]
    [InlineData("""{"ticket_id":5,"note":"x","emailto":"someone@example.test"}""", "emailto")]
    [InlineData("""{"ticket_id":5,"note":"x","isBulkEmail":true}""", "isBulkEmail")]
    public async Task Truthy_send_flags_raise_a_write_to_side_effect(string body, string flag) {
        await using var h = await RawApiHarness.CreateAsync();

        var result = await h.InvokeAsync("/api/Actions", body: body);

        Assert.True(result.GetProperty("dry_run").GetBoolean());
        Assert.Equal("side-effect", result.GetProperty("tier").GetString());
        Assert.Contains(result.GetProperty("why").EnumerateArray(), w => w.GetString()!.Contains("sets " + flag, StringComparison.Ordinal));
        Assert.Equal(0, h.Halo.Count("POST", "/api/Actions"));
    }

    [Theory]
    [InlineData("""{"ticket_id":5,"note":"x","sendemail":false}""")]
    [InlineData("""{"ticket_id":5,"note":"x","sendsms":0,"emailto":"","send_survey":"false","isBulkEmail":null}""")]
    public async Task Falsy_send_flags_leave_a_plain_write(string body) {
        await using var h = await RawApiHarness.CreateAsync();

        var result = await h.InvokeAsync("/api/Actions", body: body);

        Assert.True(result.GetProperty("executed").GetBoolean());
        Assert.Equal("write", result.GetProperty("tier").GetString());
        Assert.Equal(1, h.Halo.Count("POST", "/api/Actions"));
    }

    [Fact]
    public async Task Send_flags_on_the_ticket_schema_raise_too() {
        await using var h = await RawApiHarness.CreateAsync();

        var result = await h.InvokeAsync("/api/Tickets", body: """{"summary":"x","sendack":true}""");

        Assert.Equal("side-effect", result.GetProperty("tier").GetString());
    }

    [Fact]
    public async Task Read_only_mode_allows_only_gets() {
        await using var h = await RawApiHarness.CreateAsync(RawApiHarness.Options((ApiPolicyOptions.ReadOnlyEnv, "true")));

        await h.GetAsync("/api/Tickets");
        var ex = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync("/api/Tickets", body: """{"summary":"x"}"""));

        Assert.Contains("read-only", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, h.Halo.Count("POST", "/api/Tickets"));
        Assert.Contains("denied: the server is read-only",
            JsonElement.Parse(h.Api.Search("create ticket", null, "POST", null)).GetProperty("hits")[0].GetProperty("policy").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_lower_max_tier_turns_writes_into_confirmations_and_refuses_sensitive_reads() {
        await using var h = await RawApiHarness.CreateAsync(RawApiHarness.Options((ApiPolicyOptions.MaxTierEnv, "read")));

        var write = await h.InvokeAsync("/api/Tickets", body: """{"summary":"x"}""");
        var sensitive = await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/Control"));

        Assert.True(write.GetProperty("dry_run").GetBoolean());
        Assert.Contains("above HALOPSA_API_MAX_TIER (read)", sensitive.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_higher_max_tier_runs_side_effects_without_confirmation() {
        await using var h = await RawApiHarness.CreateAsync(RawApiHarness.Options((ApiPolicyOptions.MaxTierEnv, "side-effect")));

        var result = await h.InvokeAsync("/api/Invoice/7/void");

        Assert.True(result.GetProperty("executed").GetBoolean());
        Assert.Equal("7", result.GetProperty("record_id").GetString());
    }

    [Fact]
    public async Task Allow_patterns_scope_reachable_operations_and_deny_wins() {
        await using var h = await RawApiHarness.CreateAsync(RawApiHarness.Options(
            (ApiPolicyOptions.AllowEnv, "/Tickets*, GET /Client"), (ApiPolicyOptions.DenyEnv, "/api/Tickets/*")));

        await h.GetAsync("/api/Tickets");
        await h.GetAsync("/api/Client");
        var denied = await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/Tickets/5"));
        var notAllowed = await Assert.ThrowsAsync<ToolInputException>(() => h.GetAsync("/api/Asset"));

        Assert.Contains("HALOPSA_API_DENY", denied.Message, StringComparison.Ordinal);
        Assert.Contains("not in HALOPSA_API_ALLOW", notAllowed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Blocked_operations_open_only_to_an_allow_pattern_that_names_them() {
        await using var wildcard = await RawApiHarness.CreateAsync(RawApiHarness.Options((ApiPolicyOptions.AllowEnv, "*")));
        await using var named = await RawApiHarness.CreateAsync(RawApiHarness.Options((ApiPolicyOptions.AllowEnv, "*,/KeyVault,/Application")));

        await Assert.ThrowsAsync<ToolInputException>(() => wildcard.GetAsync("/api/KeyVault"));
        var read = await named.GetAsync("/api/KeyVault");
        var write = await named.InvokeAsync("/api/Application");

        Assert.Equal("blocked", read.GetProperty("tier").GetString());
        Assert.True(write.GetProperty("dry_run").GetBoolean());
        Assert.True(write.TryGetProperty("confirmation_token", out _));
    }

    [Fact]
    public async Task Admin_and_delete_switches_enable_those_tiers_behind_confirmation() {
        await using var h = await RawApiHarness.CreateAsync(RawApiHarness.Options(
            (ApiPolicyOptions.AllowAdminEnv, "true"), (ApiPolicyOptions.AllowDeleteEnv, "1")));

        var admin = await h.InvokeAsync("/api/Control", body: """{"setting":"x"}""");
        var delete = await h.InvokeAsync("/api/Tickets/5", "DELETE");

        Assert.Equal("admin", admin.GetProperty("tier").GetString());
        Assert.True(admin.TryGetProperty("confirmation_token", out _));
        Assert.Equal("destructive", delete.GetProperty("tier").GetString());
        Assert.True(delete.TryGetProperty("confirmation_token", out _));
        Assert.DoesNotContain(h.Halo.Calls, c => c.Method != "GET");
    }

    [Theory]
    [InlineData(ApiPolicyOptions.MaxTierEnv, "bogus")]
    [InlineData(ApiPolicyOptions.MaxTierEnv, "blocked")]
    [InlineData(ApiPolicyOptions.ReadOnlyEnv, "maybe")]
    [InlineData(ApiPolicyOptions.AllowAdminEnv, "2")]
    [InlineData(ApiPolicyOptions.AllowDeleteEnv, "on")]
    [InlineData(ApiPolicyOptions.AllowEnv, "Tickets")]
    [InlineData(ApiPolicyOptions.DenyEnv, "PATCH /Tickets")]
    [InlineData(ApiPolicyOptions.DenyEnv, "GET  ")]
    [InlineData(ApiPolicyOptions.RequireHumanConfirmationEnv, "sometimes")]
    public void Invalid_switch_values_fail_at_startup(string key, string value) {
        var ex = Assert.Throws<InvalidOperationException>(() => RawApiHarness.Options((key, value)));
        Assert.Contains(key, ex.Message, StringComparison.Ordinal);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value, ["HALOPSA_CACHE"] = "off" })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new Modules.HaloPsa.HaloPsaModuleRegistrar().Register(new Microsoft.Extensions.DependencyInjection.ServiceCollection(), configuration));
    }

    [Fact]
    public void Defaults_allow_up_to_write_with_admin_and_delete_off() {
        var options = RawApiHarness.Options();

        Assert.Equal(ApiRiskTier.Write, options.MaxTier);
        Assert.False(options.ReadOnly || options.AllowAdmin || options.AllowDelete || options.RequireHumanConfirmation);
        Assert.Empty(options.Allow);
        Assert.Empty(options.Deny);
    }
}

public sealed class ApiConfirmationTests {
    private const string Void7 = "/api/Invoice/7/void";

    [Fact]
    public async Task A_dry_run_shows_the_target_and_returns_a_token_that_executes_once() {
        await using var h = await RawApiHarness.CreateAsync(RawApiHarness.Options((ApiPolicyOptions.AllowDeleteEnv, "true")));
        h.Halo.Responses["GET /api/Tickets/5"] = """{"id":5,"summary":"Printer down","secret_code":"s3cr3t"}""";

        var dryRun = await h.InvokeAsync("/api/Tickets/5", "DELETE");
        var token = dryRun.GetProperty("confirmation_token").GetString()!;

        Assert.Equal("DELETE /Tickets/{id}", dryRun.GetProperty("operation").GetString());
        Assert.Equal("destructive", dryRun.GetProperty("tier").GetString());
        Assert.Equal("5", dryRun.GetProperty("record_id").GetString());
        var target = dryRun.GetProperty("target");
        Assert.Equal("/api/Tickets/5", target.GetProperty("endpoint").GetString());
        Assert.Equal("Printer down", target.GetProperty("record").GetProperty("summary").GetString());
        Assert.Equal(ApiRedactor.Mask, target.GetProperty("record").GetProperty("secret_code").GetString());
        Assert.Equal(0, h.Halo.Count("DELETE", "/api/Tickets/5"));

        var executed = await h.InvokeAsync("/api/Tickets/5", "DELETE", confirm: true, token: token);
        Assert.True(executed.GetProperty("executed").GetBoolean());
        Assert.Equal(1, h.Halo.Count("DELETE", "/api/Tickets/5"));

        var replay = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync("/api/Tickets/5", "DELETE", confirm: true, token: token));
        Assert.Contains("already been used", replay.Message, StringComparison.Ordinal);
        Assert.Equal(1, h.Halo.Count("DELETE", "/api/Tickets/5"));
    }

    [Fact]
    public async Task A_token_for_a_different_body_path_or_session_is_rejected() {
        await using var h = await RawApiHarness.CreateAsync();
        const string body = """{"ticket_id":5,"note":"hello","sendemail":true}""";
        string Token(JsonElement e) => e.GetProperty("confirmation_token").GetString()!;

        var forBody = Token(await h.InvokeAsync("/api/Actions", body: body));
        var forPath = Token(await h.InvokeAsync(Void7));
        var forSession = Token(await h.InvokeAsync(Void7));
        var other = await h.OtherSessionClientAsync();

        var changedBody = await Assert.ThrowsAsync<ToolInputException>(() =>
            h.InvokeAsync("/api/Actions", body: body.Replace("hello", "changed", StringComparison.Ordinal), confirm: true, token: forBody));
        var changedPath = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync("/api/Invoice/8/void", confirm: true, token: forPath));
        var changedSession = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync(Void7, confirm: true, token: forSession, client: other));

        Assert.All(new[] { changedBody, changedPath, changedSession },
            ex => Assert.Contains("different request or session", ex.Message, StringComparison.Ordinal));
        Assert.DoesNotContain(h.Halo.Calls, c => c.Method == "POST");

        var stillGood = await h.InvokeAsync(Void7, confirm: true, token: forSession);
        Assert.True(stillGood.GetProperty("executed").GetBoolean());
    }

    [Fact]
    public async Task Tokens_expire_after_five_minutes() {
        await using var h = await RawApiHarness.CreateAsync();
        var token = (await h.InvokeAsync(Void7)).GetProperty("confirmation_token").GetString()!;

        h.Clock.Advance(ApiConfirmationTokens.Lifetime + TimeSpan.FromSeconds(1));
        var ex = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync(Void7, confirm: true, token: token));

        Assert.Contains("expired", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, h.Halo.Count("POST", Void7));
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("AAAA")]
    public async Task Forged_tokens_are_rejected(string token) {
        await using var h = await RawApiHarness.CreateAsync();

        var ex = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync(Void7, confirm: true, token: token));

        Assert.Contains("invalid", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_needs_confirm_true_and_confirm_false_previews_any_write() {
        await using var h = await RawApiHarness.CreateAsync();
        var token = (await h.InvokeAsync(Void7)).GetProperty("confirmation_token").GetString()!;

        var withoutConfirm = await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync(Void7, token: token));
        var preview = await h.InvokeAsync("/api/Tickets", body: """{"id":12,"summary":"x"}""", confirm: false);

        Assert.Contains("confirm=true", withoutConfirm.Message, StringComparison.Ordinal);
        Assert.True(preview.GetProperty("dry_run").GetBoolean());
        Assert.False(preview.TryGetProperty("confirmation_token", out _));
        Assert.Equal("12", preview.GetProperty("record_id").GetString());
        Assert.Equal("/api/Tickets/12", preview.GetProperty("target").GetProperty("endpoint").GetString());
        Assert.Equal(0, h.Halo.Count("POST", "/api/Tickets"));
    }

    [Fact]
    public async Task A_dry_run_reads_an_action_with_the_ticket_id_from_the_body() {
        await using var h = await RawApiHarness.CreateAsync();
        h.Halo.Responses["GET /api/Actions/56"] = """{"id":56,"ticket_id":24,"note":"Old note"}""";

        var preview = await h.InvokeAsync("/api/Actions", body: """{"id":56,"ticket_id":24,"note":"New"}""", confirm: false);

        var target = preview.GetProperty("target");
        Assert.Equal("Old note", target.GetProperty("record").GetProperty("note").GetString());
        var read = Assert.Single(h.Halo.Calls, c => c is { Method: "GET", Path: "/api/Actions/56" });
        Assert.Equal("24", read.Query["ticket_id"]);
        Assert.Equal(0, h.Halo.Count("POST", "/api/Actions"));
    }

    [RedisFact]
    public async Task Tokens_verify_on_any_replica_and_run_once_across_replicas() {
        using var redis = await StackExchange.Redis.ConnectionMultiplexer.ConnectAsync(RedisTokenStoreTests.ConnectionString!);
        var clock = new ManualTimeProvider();
        var keyRing = DataProtectionProvider.Create("HaloPsaMcp.Tests.SharedKeyRing");
        var replicaA = new ApiConfirmationTokens(keyRing, new RedisApiConfirmationReplayStore(redis, clock), clock);
        var replicaB = new ApiConfirmationTokens(keyRing, new RedisApiConfirmationReplayStore(redis, clock), clock);
        var binding = ApiConfirmationBinding.For("POST", "/api/Invoice/7/void", null, "session-" + Guid.NewGuid().ToString("N"));

        var (token, _) = replicaA.Issue(binding);

        Assert.Equal(ApiConfirmationResult.Valid, await replicaB.RedeemAsync(token, binding, CancellationToken.None));
        Assert.Equal(ApiConfirmationResult.Replayed, await replicaA.RedeemAsync(token, binding, CancellationToken.None));
    }

    [Fact]
    public void Binding_normalises_the_path_but_not_the_body() {
        var a = ApiConfirmationBinding.For("post", "/api/Tickets/5?b=2&a=1", null, "s");
        var b = ApiConfirmationBinding.For("POST", "/tickets/5/?a=1&b=2", null, "s");
        var c = ApiConfirmationBinding.For("POST", "/api/Tickets/5", System.Text.Json.Nodes.JsonNode.Parse("""{"a":1}"""), "s");

        Assert.Equal(a.Digest(), b.Digest());
        Assert.NotEqual(Convert.ToHexString(a.Digest()), Convert.ToHexString(c.Digest()));
    }
}

public sealed class ApiWriteAuditTests {
    [Fact]
    public async Task Executed_pending_and_rejected_writes_are_logged_without_the_body() {
        await using var h = await RawApiHarness.CreateAsync();
        h.Halo.Responses["POST /api/Actions"] = """[{"id":901,"ticket_id":5}]""";
        const string marker = "BODY-MARKER-7f3a";

        await h.InvokeAsync("/api/Actions", body: $$"""{"ticket_id":5,"note":"{{marker}}","sendemail":false}""");
        await h.InvokeAsync("/api/Actions", body: $$"""{"ticket_id":5,"note":"{{marker}}","sendemail":true}""");
        await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync("/api/Control", body: $$"""{"setting":"{{marker}}"}"""));
        await Assert.ThrowsAsync<ToolInputException>(() => h.InvokeAsync("/api/Actions", body: $$"""{"nope_{{marker}}":1}"""));

        var lines = h.ApiLogLines.ToList();
        Assert.Contains(lines, l => l.StartsWith("api_write op=POST /Actions tier=write record=901 outcome=ok", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("api_write op=POST /Actions tier=side-effect record=new outcome=confirmation_pending", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("api_write op=POST /Control tier=admin record=new outcome=rejected", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("api_write op=POST /Actions tier=write record=new outcome=rejected reason=invalid input", StringComparison.Ordinal));
        Assert.DoesNotContain(h.Logs.Entries, e => e.Message.Contains(marker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_writes_are_logged_with_the_status() {
        await using var h = await RawApiHarness.CreateAsync();
        h.Halo.Handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("nope") };

        await Assert.ThrowsAsync<HaloPsaApiException>(() => h.InvokeAsync("/api/Tickets", body: """{"id":33,"summary":"x"}"""));

        Assert.Contains(h.ApiLogLines, l => l.StartsWith("api_write op=POST /Tickets tier=write record=33 outcome=failed:400", StringComparison.Ordinal));
    }
}

public sealed class ApiToolSurfaceTests {
    private static readonly string[] CatalogTools = ["halopsa_api_search", "halopsa_api_describe", "halopsa_api_get", "halopsa_api_invoke"];

    [Fact]
    public void The_catalog_tools_replace_the_generic_api_call_tool() {
        var names = McpSchemaEndpoint.BuildSchemaDocument().GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).ToList();

        Assert.DoesNotContain("halopsa_api_call", names);
        Assert.All(CatalogTools, tool => Assert.Contains(tool, names));
    }

    [Fact]
    public void Reads_are_read_only_and_invoke_is_destructive() {
        var attributes = typeof(HaloPsaMcpTools).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .OfType<McpServerToolAttribute>()
            .Where(a => CatalogTools.Contains(a.Name))
            .ToDictionary(a => a.Name!);

        Assert.True(attributes["halopsa_api_search"].ReadOnly);
        Assert.True(attributes["halopsa_api_describe"].ReadOnly);
        Assert.True(attributes["halopsa_api_get"].ReadOnly);
        Assert.False(attributes["halopsa_api_invoke"].ReadOnly);
        Assert.True(attributes["halopsa_api_invoke"].Destructive);
    }
}

public sealed class ApiBodyHelpersTests {
    [Fact]
    public void Suggestions_use_edit_distance_or_prefix() {
        string[] fields = ["summary", "details", "client_id", "emailtolist", "emailtolistsupplier"];

        Assert.Equal(["summary"], ApiBodyValidator.Suggest("sumary", fields));
        Assert.Equal(["client_id"], ApiBodyValidator.Suggest("clientid", fields));
        Assert.Equal(["emailtolist", "emailtolistsupplier"], ApiBodyValidator.Suggest("emailto", fields));
        Assert.Empty(ApiBodyValidator.Suggest("xyz", fields));
    }

    [Theory]
    [InlineData("password", true)]
    [InlineData("Client_Secret", true)]
    [InlineData("api_key", true)]
    [InlineData("refresh token", true)]
    [InlineData("private key", true)]
    [InlineData("connectionString", true)]
    [InlineData("credentials", true)]
    [InlineData("summary", false)]
    [InlineData("keyword", false)]
    public void Secret_names_are_recognised(string name, bool secret) {
        Assert.Equal(secret, ApiRedactor.IsSecretName(name));
    }
}
