using System.Text;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Clients;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Contracts;
using HaloPsaMcp.Modules.HaloPsa.Handlers.KnowledgeBase;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Clients;
using HaloPsaMcp.Modules.HaloPsa.Queries.Contracts;
using HaloPsaMcp.Modules.HaloPsa.Queries.KnowledgeBase;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class HaloPsaWebhookCoveredCacheTests : IDisposable {
    internal static readonly string Tenant = HaloPsaReadCache.TenantKey(
        new HaloPsaConfig { Url = "https://test.halopsa.com", ClientId = "test-client" });

    public HaloPsaWebhookCoveredCacheTests() =>
        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, "s3cret");

    public void Dispose() => Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, null);

    private static HaloPsaCacheOptions Options(string mode = "memory", params (string Key, string Value)[] extra) =>
        HaloPsaReadCacheTests.Options("reference", mode, extra);

    private static Task<GetClientResult> GetClient(HaloPsaTestHelpers.Fixture f, int id) =>
        GetClientQueryHandler.Handle(new GetClientQuery(id), f.Factory, f.ContextAccessor, CancellationToken.None);

    private static Task<ListClientsResult> ListClients(HaloPsaTestHelpers.Fixture f) =>
        ListClientsQueryHandler.Handle(new ListClientsQuery(), f.Factory, f.ContextAccessor, CancellationToken.None);

    private static Task<GetTicketResult> GetTicket(HaloPsaTestHelpers.Fixture f, int id) =>
        GetTicketQueryHandler.Handle(new GetTicketQuery(id), f.Factory, f.ContextAccessor, CancellationToken.None);

    private static Task<ListTicketsResult> ListTickets(HaloPsaTestHelpers.Fixture f) =>
        ListTicketsQueryHandler.Handle(new ListTicketsQuery(5), f.Factory, f.ContextAccessor, CancellationToken.None);

    [Fact]
    public async Task Covered_reads_are_cached_with_default_tiers_when_the_webhook_is_enabled() {
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        using var cache = new HaloPsaReadCache(Options(), NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        await GetClient(fixture, 70);
        await GetClient(fixture, 70);

        Assert.Equal(1, halo.Calls);
    }

    [Fact]
    public async Task Covered_reads_are_not_cached_when_the_webhook_is_disabled() {
        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, null);
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        using var cache = new HaloPsaReadCache(Options(), NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        await GetClient(fixture, 70);
        await GetClient(fixture, 70);

        Assert.Equal(2, halo.Calls);
    }

    [Fact]
    public async Task Webhook_ttl_zero_turns_covered_caching_off() {
        var options = Options(extra: [(HaloPsaCacheOptions.WebhookTtlEnv, "0")]);
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        using var cache = new HaloPsaReadCache(options, NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        await GetClient(fixture, 70);
        await GetClient(fixture, 70);

        Assert.False(options.CachesWebhookCoveredReads);
        Assert.Equal(2, halo.Calls);
    }

    [Fact]
    public async Task Uncovered_reads_ignore_the_webhook() {
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        using var cache = new HaloPsaReadCache(Options(), NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        for (var i = 0; i < 2; i++) {
            await ListContractsHandler.Handle(new ListContractsQuery(), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
            await GetKbArticleHandler.Handle(new GetKbArticleQuery(3), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        }

        Assert.Equal(4, halo.Calls);
    }

    [Fact]
    public void Covered_entries_use_the_webhook_ttl_in_redis_mode_and_the_tier_ttl_in_memory_mode() {
        var redis = Options("redis", (HaloPsaCacheOptions.WebhookTtlEnv, "1200"));
        var memory = Options("memory", (HaloPsaCacheOptions.WebhookTtlEnv, "1200"));

        Assert.Equal(TimeSpan.FromSeconds(1200), redis.EntryTtl(HaloPsaCacheTier.Entity, webhookCovered: true));
        Assert.Equal(TimeSpan.FromSeconds(1200), redis.EntryTtl(HaloPsaCacheTier.Reference, webhookCovered: true));
        Assert.Equal(TimeSpan.FromSeconds(60), memory.EntryTtl(HaloPsaCacheTier.Entity, webhookCovered: true));
        Assert.Equal(TimeSpan.FromSeconds(30), memory.EntryTtl(HaloPsaCacheTier.List, webhookCovered: true));
        Assert.Equal(TimeSpan.FromSeconds(900), memory.EntryTtl(HaloPsaCacheTier.Reference, webhookCovered: true));
        Assert.Null(redis.EntryTtl(HaloPsaCacheTier.Entity, webhookCovered: false));
        Assert.Equal(TimeSpan.FromSeconds(900), redis.EntryTtl(HaloPsaCacheTier.Reference, webhookCovered: false));
        Assert.True(CacheGeneration.Lifetime(Options("redis", (HaloPsaCacheOptions.WebhookTtlEnv, "172800"))) > TimeSpan.FromSeconds(172800));
    }

    [Fact]
    public void Covered_reads_are_classified_by_their_tags() {
        Assert.True(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.Client(1)]));
        Assert.True(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.Tickets]));
        Assert.True(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.RequestTypes]));
        Assert.False(HaloPsaCacheTags.IsWebhookCovered([]));
        Assert.False(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.Timesheets]));
        Assert.False(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.Ticket(1), HaloPsaCacheTags.Timesheets]));
        Assert.False(HaloPsaCacheTags.IsWebhookCovered([HaloPsaCacheTags.Sql]));
    }

    [Fact]
    public async Task A_client_webhook_evicts_that_client_and_client_lists_only() {
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        using var cache = new HaloPsaReadCache(Options(), NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        async Task ReadAll() {
            await GetClient(fixture, 70);
            await GetClient(fixture, 71);
            await ListClients(fixture);
            await GetTicket(fixture, 42);
            await ListTickets(fixture);
        }

        await ReadAll();
        await ReadAll();
        Assert.Equal(5, halo.Calls);

        var (records, tenantWide) = await HaloPsaWebhookEndpoint.EvictAsync(cache, Tenant, Encoding.UTF8.GetBytes(
            """{"id":"a","webhook_id":"b","notification_id":80,"event":"customer updated","message":"m","object_id":70,"agent_id":5,"content":{}}"""),
            CancellationToken.None);
        await ReadAll();

        Assert.Equal(new WebhookRecord(WebhookRecordType.Client, 70), Assert.Single(records));
        Assert.False(tenantWide);
        Assert.Equal(7, halo.Calls);
    }

    [Fact]
    public async Task A_ticket_webhook_evicts_that_ticket_and_ticket_lists_but_not_clients() {
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        using var cache = new HaloPsaReadCache(Options(), NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        async Task ReadAll() {
            await GetTicket(fixture, 42);
            await GetTicket(fixture, 43);
            await ListTickets(fixture);
            await GetClient(fixture, 70);
        }

        await ReadAll();
        await HaloPsaWebhookEndpoint.EvictAsync(cache, Tenant, Encoding.UTF8.GetBytes(
            """{"event":"ticket updated by agent","object_id":42,"content":{"ticket_id":42}}"""), CancellationToken.None);
        await ReadAll();

        Assert.Equal(6, halo.Calls);
    }

    [Fact]
    public async Task An_unclassifiable_webhook_falls_back_to_tenant_wide_eviction() {
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        using var cache = new HaloPsaReadCache(Options(), NullLoggerFactory.Instance);
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);

        await GetClient(fixture, 70);
        var (records, tenantWide) = await HaloPsaWebhookEndpoint.EvictAsync(cache, Tenant, Encoding.UTF8.GetBytes(
            """{"event":"invoice paid","object_id":9,"content":{}}"""), CancellationToken.None);
        await GetClient(fixture, 70);

        Assert.Equal(WebhookRecordType.Unknown, Assert.Single(records).Type);
        Assert.True(tenantWide);
        Assert.Equal(2, halo.Calls);
    }
}
