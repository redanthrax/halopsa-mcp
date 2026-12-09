using System.Net;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Metrics;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Outcomes;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Outcomes;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class HaloPsaReadCacheTests {
    private const string AllTiers = "reference,entity,list,sql";

    internal static HaloPsaCacheOptions Options(string tiers = AllTiers, string mode = "memory", params (string Key, string Value)[] extra) {
        var values = new Dictionary<string, string?> {
            [HaloPsaCacheOptions.ModeEnv] = mode,
            [HaloPsaCacheOptions.TiersEnv] = tiers
        };
        foreach (var (key, value) in extra) {
            values[key] = value;
        }
        return HaloPsaCacheOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    private static HaloPsaReadCache Cache(HaloPsaCacheOptions options) => new(options, NullLoggerFactory.Instance);

    internal sealed class FakeHalo {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public string? Body { get; set; }

        public StubHttpHandler Handler { get; }

        public FakeHalo() {
            Handler = new StubHttpHandler {
                Responder = req => {
                    var n = Interlocked.Increment(ref _calls);
                    var body = Body ?? JsonSerializer.Serialize(new {
                        id = 42,
                        owner = req.Headers.Authorization?.Parameter,
                        call = n,
                        report = new { rows = new[] { new { n } } }
                    });
                    return new HttpResponseMessage(HttpStatusCode.OK) {
                        Content = new StringContent(body, Encoding.UTF8, "application/json")
                    };
                }
            };
        }
    }

    private static string Owner(JsonElement data) => data.GetProperty("owner").GetString()!;

    [Fact]
    public async Task Second_identical_read_is_served_from_cache_and_marked() {
        var halo = new FakeHalo();
        using var cache = Cache(Options("reference"));
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);
        using var observation = HaloPsaCacheObservation.Begin();

        var first = await ListStatusesQueryHandler.Handle(new ListStatusesQuery(0), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        Assert.Null(observation.OldestHit);
        var second = await ListStatusesQueryHandler.Handle(new ListStatusesQuery(0), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        Assert.Equal(1, halo.Calls);
        Assert.Equal(first.Data.GetRawText(), second.Data.GetRawText());
        Assert.NotNull(observation.OldestHit);
        Assert.Equal(1, cache.Metrics.Hits(HaloPsaCacheTier.Reference));
        Assert.Equal(1, cache.Metrics.Misses(HaloPsaCacheTier.Reference));
    }

    [Fact]
    public async Task Clear_cache_tool_forces_the_next_read_to_HaloPsa() {
        var halo = new FakeHalo();
        using var cache = Cache(Options("reference"));
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);
        var appConfig = new AppConfig { AuthBaseUrl = "http://localhost:3000", PublicBaseUrl = "http://localhost:3000" };

        await ListStatusesQueryHandler.Handle(new ListStatusesQuery(0), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        var cleared = await HaloPsaMcpTools.HalopsaClearCache(fixture.Factory, fixture.ContextAccessor, appConfig);
        var fresh = await ListStatusesQueryHandler.Handle(new ListStatusesQuery(0), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        Assert.True(JsonElement.Parse(cleared).GetProperty("success").GetBoolean());
        Assert.Equal(2, halo.Calls);
        Assert.Equal(2, fresh.Data.GetProperty("call").GetInt32());
    }

    [Fact]
    public async Task Two_users_making_the_same_request_never_share_a_cached_response() {
        var halo = new FakeHalo();
        using var cache = Cache(Options());
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);
        var alice = await fixture.SignInAsync("halo_access_alice");
        var bob = await fixture.SignInAsync("halo_access_bob");

        async Task<JsonElement> ReadAs(Microsoft.AspNetCore.Http.HttpContext user) {
            fixture.ContextAccessor.HttpContext = user;
            return (await GetTicketQueryHandler.Handle(new GetTicketQuery(42), fixture.Factory, fixture.ContextAccessor, CancellationToken.None)).Data;
        }

        var aliceFirst = await ReadAs(alice);
        var bobFirst = await ReadAs(bob);
        var aliceAgain = await ReadAs(alice);
        var bobAgain = await ReadAs(bob);

        Assert.Equal(2, halo.Calls);
        Assert.Equal("halo_access_alice", Owner(aliceFirst));
        Assert.Equal("halo_access_bob", Owner(bobFirst));
        Assert.Equal("halo_access_alice", Owner(aliceAgain));
        Assert.Equal("halo_access_bob", Owner(bobAgain));
    }

    [Fact]
    public async Task Updating_a_ticket_evicts_it_for_every_user_but_keeps_other_tickets() {
        var halo = new FakeHalo();
        using var cache = Cache(Options("entity"));
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);
        var alice = await fixture.SignInAsync("halo_access_alice");
        var bob = await fixture.SignInAsync("halo_access_bob");

        async Task GetAs(Microsoft.AspNetCore.Http.HttpContext user, int id) {
            fixture.ContextAccessor.HttpContext = user;
            await GetTicketQueryHandler.Handle(new GetTicketQuery(id), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        }

        await GetAs(alice, 42);
        await GetAs(bob, 42);
        await GetAs(alice, 43);
        await GetAs(alice, 42);
        Assert.Equal(3, halo.Calls);

        fixture.ContextAccessor.HttpContext = alice;
        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 42, Summary: "s")),
            fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        Assert.Equal(4, halo.Calls);

        await GetAs(alice, 42);
        await GetAs(bob, 42);
        await GetAs(alice, 43);
        Assert.Equal(6, halo.Calls);
    }

    [Fact]
    public async Task Adding_an_action_evicts_the_tickets_action_list() {
        var halo = new FakeHalo();
        using var cache = Cache(Options("entity"));
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        await ListActionsQueryHandler.Handle(new ListActionsQuery(11, 5), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await ListActionsQueryHandler.Handle(new ListActionsQuery(11, 5), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await AddActionCommandHandler.Handle(
            new AddActionCommand(new AddActionRequest(TicketId: 11, OutcomeId: 3)),
            fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await ListActionsQueryHandler.Handle(new ListActionsQuery(11, 5), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        Assert.Equal(3, halo.Calls);
        Assert.True(cache.Metrics.Evictions > 0);
    }

    [Fact]
    public async Task Entries_over_the_size_cap_are_not_cached() {
        var halo = new FakeHalo { Body = JsonSerializer.Serialize(new { id = 1, blob = new string('x', 4096) }) };
        using var cache = Cache(Options("reference", extra: [(HaloPsaCacheOptions.MaxEntryBytesEnv, "1024")]));
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        var first = await GetOutcomes(fixture);
        var second = await GetOutcomes(fixture);

        Assert.Equal(2, halo.Calls);
        Assert.Equal(4096, second.GetProperty("blob").GetString()!.Length);
        Assert.Equal(first.GetRawText(), second.GetRawText());
        Assert.True(cache.Metrics.Oversize >= 1);

        halo.Body = """{"id":1}""";
        await GetOutcomes(fixture);
        await GetOutcomes(fixture);
        Assert.Equal(3, halo.Calls);
    }

    private static async Task<JsonElement> GetOutcomes(HaloPsaTestHelpers.Fixture fixture) =>
        (await GetOutcomesQueryHandler.Handle(
            new GetOutcomesQuery(), fixture.Factory, fixture.ContextAccessor, CancellationToken.None)).Data;

    [Fact]
    public async Task Cache_off_sends_every_read_to_HaloPsa() {
        var halo = new FakeHalo();
        using var cache = Cache(Options(mode: "off"));
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);
        using var observation = HaloPsaCacheObservation.Begin();

        for (var i = 0; i < 3; i++) {
            await ListStatusesQueryHandler.Handle(new ListStatusesQuery(0), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
            await GetTicketQueryHandler.Handle(new GetTicketQuery(42), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
            await ExecuteQueryQueryHandler.Handle(new ExecuteQueryQuery("SELECT TOP 1 Faultid FROM FAULTS"), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        }

        Assert.False(cache.IsActive);
        Assert.Equal(9, halo.Calls);
        Assert.Null(observation.OldestHit);
    }

    [Fact]
    public async Task Default_settings_cache_only_reference_data() {
        var halo = new FakeHalo();
        var options = HaloPsaCacheOptions.FromConfiguration(new ConfigurationBuilder().Build());
        using var cache = Cache(options);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        for (var i = 0; i < 2; i++) {
            await ListStatusesQueryHandler.Handle(new ListStatusesQuery(0), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
            await GetTicketQueryHandler.Handle(new GetTicketQuery(42), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
            await ListTicketsQueryHandler.Handle(new ListTicketsQuery(5), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
            await ExecuteQueryQueryHandler.Handle(new ExecuteQueryQuery("SELECT TOP 1 Faultid FROM FAULTS"), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        }

        Assert.Equal(HaloPsaCacheMode.Memory, options.Mode);
        Assert.Equal(HaloPsaCacheTier.Reference, Assert.Single(options.Tiers));
        Assert.Equal(7, halo.Calls);
    }

    [Fact]
    public async Task Sql_is_keyed_by_normalized_text_and_evicted_by_any_write() {
        var halo = new FakeHalo();
        using var cache = Cache(Options("sql"));
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        Task Query(string sql) => ExecuteQueryQueryHandler.Handle(new ExecuteQueryQuery(sql), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        await Query("SELECT TOP 1 Faultid FROM FAULTS WHERE Symptom = 'a  b'");
        await Query("  SELECT   TOP 1\n Faultid FROM FAULTS WHERE Symptom = 'a  b' ");
        Assert.Equal(1, halo.Calls);

        await Query("SELECT TOP 1 Faultid FROM FAULTS WHERE Symptom = 'a b'");
        Assert.Equal(2, halo.Calls);

        await CreateTicketCommandHandler.Handle(
            new CreateTicketCommand(new CreateTicketRequest { Summary = "new" }), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await Query("SELECT TOP 1 Faultid FROM FAULTS WHERE Symptom = 'a  b'");
        Assert.Equal(4, halo.Calls);
    }

    [Fact]
    public async Task Api_call_is_never_cached_and_its_writes_evict_cached_lists() {
        var halo = new FakeHalo();
        using var cache = Cache(Options());
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        await ApiCallQueryHandler.Handle(new ApiCallQuery("/api/Agent"), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await ApiCallQueryHandler.Handle(new ApiCallQuery("/api/Agent"), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        Assert.Equal(2, halo.Calls);

        await ListTicketsQueryHandler.Handle(new ListTicketsQuery(5), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await ListStatusesQueryHandler.Handle(new ListStatusesQuery(0), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await ApiCallQueryHandler.Handle(new ApiCallQuery("/api/Invoice", "POST", """{"id":1}"""), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await ListTicketsQueryHandler.Handle(new ListTicketsQuery(5), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await ListStatusesQueryHandler.Handle(new ListStatusesQuery(0), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        Assert.Equal(7, halo.Calls);
    }

    [Fact]
    public async Task Metrics_report_hits_misses_and_evictions() {
        var halo = new FakeHalo();
        using var cache = Cache(Options());
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        await GetTicketQueryHandler.Handle(new GetTicketQuery(42), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await GetTicketQueryHandler.Handle(new GetTicketQuery(42), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await CreateTicketCommandHandler.Handle(
            new CreateTicketCommand(new CreateTicketRequest { Summary = "new" }), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);

        var sb = new StringBuilder();
        MetricsEndpoint.AppendCacheCounters(sb, cache.Metrics);
        var text = sb.ToString();

        Assert.Contains("halopsa_mcp_cache_hits_total{tier=\"entity\"} 1", text, StringComparison.Ordinal);
        Assert.Contains("halopsa_mcp_cache_misses_total{tier=\"entity\"} 1", text, StringComparison.Ordinal);
        Assert.Contains("halopsa_mcp_cache_hits_total{tier=\"reference\"} 0", text, StringComparison.Ordinal);
        Assert.Contains("halopsa_mcp_cache_evictions_total 2", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE halopsa_mcp_cache_oversize_total counter", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Cached_results_get_a_notice_with_cached_at_and_how_to_refresh() {
        var cachedAt = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var result = new CallToolResult { Content = [new TextContentBlock { Text = "{\"id\":1}" }] };

        HaloPsaCacheObservation.AppendNotice(result, cachedAt, cachedAt.AddSeconds(12));

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.StartsWith("{\"id\":1}\n\n[cache] Served from cache: cached_at=2026-12-08T10:00:00Z (age 12s).", text, StringComparison.Ordinal);
        Assert.Contains(HaloPsaCacheObservation.ClearCacheToolName, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Fresh_and_failed_results_get_no_notice() {
        var fresh = new CallToolResult { Content = [new TextContentBlock { Text = "{}" }] };
        var failed = new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "boom" }] };

        HaloPsaCacheObservation.AppendNotice(fresh, null, DateTimeOffset.UtcNow);
        HaloPsaCacheObservation.AppendNotice(failed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        Assert.Equal("{}", ((TextContentBlock)fresh.Content[0]).Text);
        Assert.Equal("boom", ((TextContentBlock)failed.Content[0]).Text);
    }

    [Theory]
    [InlineData("  SELECT   TOP 1\n\tx FROM T  ", "SELECT TOP 1 x FROM T")]
    [InlineData("SELECT 'a  b' ,  [c  d]", "SELECT 'a  b' , [c  d]")]
    [InlineData("SELECT 'it''s   x'   FROM T", "SELECT 'it''s   x' FROM T")]
    public void Sql_normalization_collapses_whitespace_outside_literals(string sql, string expected) =>
        Assert.Equal(expected, HaloPsaReadCache.NormalizeSql(sql));

    [Theory]
    [InlineData(HaloPsaCacheOptions.ModeEnv, "disk")]
    [InlineData(HaloPsaCacheOptions.TiersEnv, "reference,bogus")]
    [InlineData(HaloPsaCacheOptions.TiersEnv, "1")]
    [InlineData("HALOPSA_CACHE_ENTITY_TTL_SECONDS", "-5")]
    [InlineData(HaloPsaCacheOptions.MaxEntryBytesEnv, "0")]
    public void Invalid_settings_fail_at_startup(string key, string value) {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();
        Assert.Throws<InvalidOperationException>(() => HaloPsaCacheOptions.FromConfiguration(configuration));
    }

    [Fact]
    public void Ttl_overrides_apply_and_zero_disables_a_tier() {
        var options = Options(AllTiers, extra: [
            ("HALOPSA_CACHE_REFERENCE_TTL_SECONDS", "120"),
            ("HALOPSA_CACHE_LIST_TTL_SECONDS", "0"),
            (HaloPsaCacheOptions.MemoryLimitMbEnv, "8")
        ]);

        Assert.Equal(TimeSpan.FromSeconds(120), options.Ttls[HaloPsaCacheTier.Reference]);
        Assert.Equal(TimeSpan.FromSeconds(60), options.Ttls[HaloPsaCacheTier.Entity]);
        Assert.DoesNotContain(HaloPsaCacheTier.List, options.Tiers);
        Assert.Contains(HaloPsaCacheTier.Sql, options.Tiers);
        Assert.Equal(8L * 1024 * 1024, options.MemoryLimitBytes);
    }
}
