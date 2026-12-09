using System.Text;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.Common.Metrics;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class ApiCachePolicyTests {
    private readonly ApiCatalog _catalog = ApiCatalogFixture.Catalog();
    private readonly ApiCachePolicy _policy = new(ApiCatalogFixture.Overlay);

    private ApiPathMatch Match(string method, string path) => _catalog.Match(path, method)[0];

    private ApiReadCaching? Read(string path) {
        var match = Match("GET", path);
        return _policy.Read(match.Operation, match);
    }

    private ApiWriteEviction Write(string method, string path, string? body = null) {
        var match = Match(method, path);
        return _policy.Write(match.Operation, match, body is null ? null : JsonNode.Parse(body));
    }

    private static ApiPathMatch Synthetic(string method, string path, string area, Dictionary<string, string>? values = null) =>
        new(new ApiOperation {
            Id = method + " " + path,
            Method = method,
            Path = path,
            Area = area,
            Parameters = [],
            Body = ApiBody.None,
            Tier = method == "GET" ? ApiRiskTier.Read : ApiRiskTier.Write
        }, values ?? []);

    [Theory]
    [InlineData("/api/Status", "Reference", "c:status")]
    [InlineData("/api/Tickets/5", "Entity", "e:tickets:5")]
    [InlineData("/api/Tickets", "List", "c:tickets")]
    [InlineData("/api/Client", "List", "c:client")]
    [InlineData("/api/Actions", "List", "c:actions")]
    public void Reads_get_a_tier_and_a_resource_tag_from_the_catalog(string path, string tier, string tag) {
        var caching = Read(path);

        Assert.NotNull(caching);
        Assert.Equal(tier, caching.Tier.ToString());
        Assert.Equal(tag, Assert.Single(caching.Tags));
    }

    [Theory]
    [InlineData("/api/Control")]
    [InlineData("/api/KeyVault")]
    [InlineData("/api/Application")]
    public void Read_sensitive_and_blocked_reads_are_never_cached(string path) => Assert.Null(Read(path));

    [Fact]
    public void Lookup_like_areas_are_reference_data() {
        string[] expected = ["Status", "Outcome", "TicketType", "Category", "Lookup", "Team", "Agent", "Tax", "Currency", "Holiday", "FieldInfo"];

        Assert.All(expected, area => Assert.Contains(area, ApiCatalogFixture.Overlay.ReferenceAreas, StringComparer.OrdinalIgnoreCase));
        var entity = _policy.Read(Synthetic("GET", "/TicketType/{id}", "TicketType").Operation,
            Synthetic("GET", "/TicketType/{id}", "TicketType", new() { ["id"] = "7" }));
        Assert.Equal(HaloPsaCacheTier.Reference, entity!.Tier);
        Assert.Equal("e:tickettype:7", Assert.Single(entity.Tags));
    }

    [Theory]
    [InlineData("POST", "/api/Tickets", """{"summary":"new"}""", "c:tickets")]
    [InlineData("POST", "/api/Tickets", """[{"id":5},{"id":"6"},{"summary":"new"}]""", "c:tickets,e:tickets:5,e:tickets:6")]
    [InlineData("DELETE", "/api/Tickets/5", null, "e:tickets:5,c:tickets")]
    [InlineData("POST", "/api/Tickets/View", null, "r:tickets")]
    [InlineData("POST", "/api/Actions", """{"ticket_id":5,"note":"x"}""", "c:actions,c:tickets,e:tickets:5,r:timesheet")]
    [InlineData("POST", "/api/Actions", """{"id":9,"note":"x"}""", "c:actions,e:actions:9,r:tickets,r:timesheet")]
    [InlineData("POST", "/api/Invoice/7/void", null, "e:invoice:7,c:invoice")]
    public void Writes_evict_their_own_resource_plus_mapped_dependencies(string method, string path, string? body, string expected) {
        var eviction = Write(method, path, body);

        Assert.Equal("resource", eviction.Scope);
        Assert.Equal(expected.Split(','), eviction.Tags);
    }

    [Fact]
    public void Dependencies_report_their_resources() =>
        Assert.Equal(["actions", "tickets", "timesheet"], Write("POST", "/api/Actions", """{"ticket_id":5}""").Resources);

    [Fact]
    public void Dependencies_that_need_an_id_are_skipped_without_one() {
        var site = Synthetic("POST", "/Site", "Site");

        Assert.Equal(["c:site"], _policy.Write(site.Operation, site, JsonNode.Parse("""{"name":"x"}""")).Tags);
        Assert.Equal(["c:site", "e:site:3", "c:client", "e:client:70"],
            _policy.Write(site.Operation, site, JsonNode.Parse("""{"id":3,"client_id":70}""")).Tags);
    }

    [Fact]
    public void Writes_to_too_many_records_evict_the_whole_resource() {
        var body = new JsonArray([.. Enumerable.Range(1, 101).Select(i => (JsonNode)new JsonObject { ["id"] = i })]);
        var tickets = Match("POST", "/api/Tickets");

        Assert.Equal(["r:tickets"], _policy.Write(tickets.Operation, tickets, body).Tags);
    }

    [Fact]
    public void Areas_mapped_to_another_resource_share_its_tags() {
        var read = Synthetic("GET", "/Opportunities/{id}", "Opportunities", new() { ["id"] = "12" });
        var write = Synthetic("POST", "/Projects", "Projects");

        Assert.Equal(["e:tickets:12"], _policy.Read(read.Operation, read)!.Tags);
        Assert.Equal(["c:tickets", "e:tickets:12"], _policy.Write(write.Operation, write, JsonNode.Parse("""{"id":12}""")).Tags);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("odd area")]
    public void Writes_whose_resource_cannot_be_determined_fall_back_to_global_eviction(string area) {
        var match = Synthetic("POST", "/Mystery", area);

        var eviction = _policy.Write(match.Operation, match, null);

        Assert.Null(eviction.Tags);
        Assert.Equal("global", eviction.Scope);
    }

    [Fact]
    public void Typed_tool_tags_are_the_catalog_resource_tags() {
        Assert.Equal(HaloPsaCacheTags.Ticket(5), Assert.Single(Read("/api/Tickets/5")!.Tags));
        Assert.Equal(HaloPsaCacheTags.Tickets, Assert.Single(Read("/api/Tickets")!.Tags));
        Assert.Equal(HaloPsaCacheTags.Clients, Assert.Single(Read("/api/Client")!.Tags));
        Assert.Equal(HaloPsaCacheTags.Assets, Assert.Single(Read("/api/Asset")!.Tags));
        Assert.Equal(HaloPsaCacheTags.Actions, Assert.Single(Read("/api/Actions")!.Tags));
    }

    [Fact]
    public void Resource_tags_name_their_resource() {
        Assert.Equal("tickets", HaloPsaCacheTags.ResourceOf("e:tickets:5"));
        Assert.Equal("client", HaloPsaCacheTags.ResourceOf("c:client"));
        Assert.Equal("site", HaloPsaCacheTags.ResourceOf("r:site"));
        Assert.Null(HaloPsaCacheTags.ResourceOf(HaloPsaCacheTags.Sql));
        Assert.Null(HaloPsaCacheTags.ResourceOf(HaloPsaCacheTags.Mutable));
        Assert.Null(HaloPsaCacheTags.ResourceOf(HaloPsaCacheTags.Identity("abc")));
        Assert.Equal("e:tickets:5", HaloPsaCacheTags.Entity("Tickets", " 005 "));
    }

    [Fact]
    public void Webhook_coverage_is_limited_to_the_record_types_webhooks_report() {
        Assert.True(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.User(3)]));
        Assert.True(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.Entity("Site", 3)]));
        Assert.True(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.RequestType(3)]));
        Assert.False(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.Actions]));
        Assert.False(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.Collection("Status")]));
        Assert.False(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.Entity("Invoice", 1)]));
    }
}

[Collection("ProcessState")]
public sealed class ApiCacheEvictionTests {
    private static HaloPsaReadCache Cache() =>
        new(HaloPsaReadCacheTests.Options("reference,entity,list,sql"), NullLoggerFactory.Instance);

    private static ApiPolicyOptions Destructive() => RawApiHarness.Options(
        (ApiPolicyOptions.AllowDeleteEnv, "true"), (ApiPolicyOptions.MaxTierEnv, "destructive"));

    private static async Task ReadTwice(RawApiHarness h, params string[] endpoints) {
        for (var i = 0; i < 2; i++) {
            foreach (var endpoint in endpoints) {
                await h.GetAsync(endpoint);
            }
        }
    }

    private static Task<GetTicketResult> TypedGetTicket(RawApiHarness h, int id) =>
        GetTicketQueryHandler.Handle(new GetTicketQuery(id), h.Fixture.Factory, h.Fixture.ContextAccessor, CancellationToken.None);

    [Fact]
    public async Task A_post_evicts_only_its_resource() {
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(cache: cache);
        string[] reads = ["/api/Tickets", "/api/Tickets/5", "/api/Client", "/api/Asset", "/api/Status", "/api/Actions"];

        await ReadTwice(h, reads);
        await h.InvokeAsync("/api/Tickets", body: """{"summary":"new"}""");
        await ReadTwice(h, reads);

        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Tickets/5"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Client"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Asset"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Status"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Actions"));
        Assert.Contains(h.ApiLogLines, l => l.StartsWith("api_write_cache op=POST /Tickets scope=resource resources=tickets", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_update_evicts_that_record_and_collections_but_not_other_records() {
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(cache: cache);
        string[] reads = ["/api/Tickets/5", "/api/Tickets/6", "/api/Tickets"];

        await ReadTwice(h, reads);
        await h.InvokeAsync("/api/Tickets", body: """{"id":5,"summary":"changed"}""");
        await ReadTwice(h, reads);

        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets/5"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Tickets/6"));
        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets"));
    }

    [Fact]
    public async Task A_delete_evicts_the_record_and_its_collection() {
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(Destructive(), cache);
        string[] reads = ["/api/Tickets/5", "/api/Tickets/6", "/api/Tickets", "/api/Client"];

        await ReadTwice(h, reads);
        var deleted = await h.InvokeAsync("/api/Tickets/5", "DELETE");
        await ReadTwice(h, reads);

        Assert.True(deleted.GetProperty("executed").GetBoolean());
        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets/5"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Tickets/6"));
        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Client"));
    }

    [Fact]
    public async Task An_action_evicts_its_ticket_through_the_dependency_map() {
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(cache: cache);
        string[] reads = ["/api/Actions", "/api/Tickets/5", "/api/Tickets/6", "/api/Client"];

        await ReadTwice(h, reads);
        await h.InvokeAsync("/api/Actions", body: """{"ticket_id":5,"note":"x"}""");
        await ReadTwice(h, reads);

        Assert.Equal(2, h.Halo.Count("GET", "/api/Actions"));
        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets/5"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Tickets/6"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Client"));
    }

    [Fact]
    public async Task Typed_and_raw_reads_of_a_ticket_are_evicted_by_either_kind_of_write() {
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(cache: cache);

        async Task ReadBoth() {
            await TypedGetTicket(h, 42);
            await h.GetAsync("/api/Tickets/42", "includedetails=true");
        }

        await ReadBoth();
        await ReadBoth();
        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets/42"));

        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 42, Summary: "typed")),
            h.Fixture.Factory, h.Fixture.ContextAccessor, CancellationToken.None);
        var afterTypedWrite = h.Halo.Count("GET", "/api/Tickets/42");
        await ReadBoth();
        Assert.Equal(afterTypedWrite + 2, h.Halo.Count("GET", "/api/Tickets/42"));

        await h.InvokeAsync("/api/Tickets", body: """{"id":42,"summary":"raw"}""");
        await ReadBoth();
        Assert.Equal(afterTypedWrite + 4, h.Halo.Count("GET", "/api/Tickets/42"));

        await h.InvokeAsync("/api/Tickets", body: """{"id":43,"summary":"other"}""");
        await ReadBoth();
        Assert.Equal(afterTypedWrite + 4, h.Halo.Count("GET", "/api/Tickets/42"));
    }

    [Fact]
    public async Task A_typed_action_evicts_raw_action_lists() {
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(cache: cache);

        await ReadTwice(h, "/api/Actions", "/api/Client");
        await AddActionCommandHandler.Handle(
            new AddActionCommand(TicketId: 11, OutcomeId: 3, NewStatusId: 5),
            h.Fixture.Factory, h.Fixture.ContextAccessor, CancellationToken.None);
        await ReadTwice(h, "/api/Actions", "/api/Client");

        Assert.Equal(2, h.Halo.Count("GET", "/api/Actions"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Client"));
    }

    [Fact]
    public async Task A_write_whose_resource_is_unknown_falls_back_to_global_eviction() {
        var data = ApiCatalogFixture.Build();
        var mystery = new ApiOperation {
            Id = "POST /Mystery", Method = "POST", Path = "/Mystery", Area = "", Parameters = [], Body = ApiBody.None, Tier = ApiRiskTier.Write
        };
        var catalog = new ApiCatalog(data with { Operations = [.. data.Operations, mystery] }, ApiCatalogFixture.Overlay.CommonFields);
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(cache: cache, catalog: catalog);

        await ReadTwice(h, "/api/Client", "/api/Tickets/5", "/api/Status");
        await h.InvokeAsync("/api/Mystery");
        await ReadTwice(h, "/api/Client", "/api/Tickets/5", "/api/Status");

        Assert.Equal(2, h.Halo.Count("GET", "/api/Client"));
        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets/5"));
        Assert.Equal(2, h.Halo.Count("GET", "/api/Status"));
        Assert.Contains(h.ApiLogLines, l => l.StartsWith("api_write_cache op=POST /Mystery scope=global resources=-", StringComparison.Ordinal));
        Assert.Equal(1, cache.Metrics.Invalidations(HaloPsaEvictionScope.Global));
    }

    [Fact]
    public async Task Eviction_scope_is_reported_in_metrics() {
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(cache: cache);

        await h.InvokeAsync("/api/Tickets", body: """{"summary":"new"}""");
        var sb = new StringBuilder();
        MetricsEndpoint.AppendCacheCounters(sb, cache.Metrics);

        Assert.Contains("halopsa_mcp_cache_invalidations_total{scope=\"resource\"} 1", sb.ToString(), StringComparison.Ordinal);
        Assert.Contains("halopsa_mcp_cache_invalidations_total{scope=\"global\"} 0", sb.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sessions_never_share_raw_reads_but_a_write_in_one_evicts_the_other() {
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(cache: cache);
        var other = await h.OtherSessionClientAsync();

        await h.GetAsync("/api/Tickets/5");
        await h.GetAsync("/api/Tickets/5", client: other);
        await h.GetAsync("/api/Tickets/5", client: other);
        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets/5"));

        await h.InvokeAsync("/api/Tickets", body: """{"id":5,"summary":"x"}""");
        await h.GetAsync("/api/Tickets/5", client: other);
        Assert.Equal(3, h.Halo.Count("GET", "/api/Tickets/5"));
    }

    [Fact]
    public async Task Webhooks_evict_raw_reads_of_covered_record_types() {
        using var cache = Cache();
        await using var h = await RawApiHarness.CreateAsync(cache: cache);
        string[] reads = ["/api/Tickets/42", "/api/Tickets/43", "/api/Client", "/api/Actions"];

        await ReadTwice(h, reads);
        await HaloPsaWebhookEndpoint.EvictAsync(cache, HaloPsaWebhookCoveredCacheTests.Tenant,
            Encoding.UTF8.GetBytes("""{"event":"ticket updated","object_id":42,"content":{"ticket_id":42}}"""), CancellationToken.None);
        await ReadTwice(h, reads);
        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets/42"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Tickets/43"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Client"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Actions"));

        await HaloPsaWebhookEndpoint.EvictAsync(cache, HaloPsaWebhookCoveredCacheTests.Tenant,
            Encoding.UTF8.GetBytes("""{"event":"client updated","object_id":70,"content":{}}"""), CancellationToken.None);
        await ReadTwice(h, reads);
        Assert.Equal(2, h.Halo.Count("GET", "/api/Client"));
        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets/42"));
    }

    [Fact]
    public async Task A_site_webhook_evicts_every_cached_site_read() {
        using var cache = Cache();
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);
        var client = await fixture.Factory.CreateClientOrThrowAsync(null);

        async Task ReadSites() {
            await client.GetCachedAsync<System.Text.Json.JsonElement>(HaloPsaCacheTier.Entity, "/api/Site/3", null,
                [HaloPsaCacheTags.Entity(HaloPsaCacheTags.SiteArea, 3)], CancellationToken.None);
            await client.GetCachedAsync<System.Text.Json.JsonElement>(HaloPsaCacheTier.List, "/api/Site", null,
                [HaloPsaCacheTags.Sites], CancellationToken.None);
        }

        await ReadSites();
        await ReadSites();
        await HaloPsaWebhookEndpoint.EvictAsync(cache, HaloPsaWebhookCoveredCacheTests.Tenant,
            Encoding.UTF8.GetBytes("""{"event":"site updated","object_id":3}"""), CancellationToken.None);
        await ReadSites();

        Assert.Equal(4, halo.Calls);
    }
}
