using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Clients;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Clients;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class HaloPsaReadCacheRedisTests : IAsyncLifetime {
    private const string AllTiers = "reference,entity,list,sql";

    private readonly IDataProtectionProvider _dp = DataProtectionProvider.Create("HaloPsaMcp.Tests");
    private ConnectionMultiplexer? _redis;

    public async Task InitializeAsync() {
        if (string.IsNullOrWhiteSpace(RedisTokenStoreTests.ConnectionString)) {
            return;
        }
        _redis = await ConnectionMultiplexer.ConnectAsync(RedisTokenStoreTests.ConnectionString);
        var db = _redis.GetDatabase();
        await _redis.GetServer(_redis.GetEndPoints()[0]).FlushDatabaseAsync(db.Database);
    }

    public async Task DisposeAsync() {
        if (_redis is not null) {
            await _redis.DisposeAsync();
        }
    }

    private HaloPsaReadCache RedisCache() =>
        new(HaloPsaReadCacheTests.Options(AllTiers, "redis"), NullLoggerFactory.Instance, _redis, _dp);

    private static Task<GetTicketResult> GetTicket(HaloPsaTestHelpers.Fixture fixture, Modules.HaloPsa.Services.HaloPsaClientFactory factory, int id) =>
        GetTicketQueryHandler.Handle(new GetTicketQuery(id), factory, fixture.ContextAccessor, CancellationToken.None);

    // HybridCache completes the caller before its L2 write finishes.
    private async Task<List<string>> KeysAsync(string pattern) {
        var server = _redis!.GetServer(_redis.GetEndPoints()[0]);
        var keys = new List<string>();
        await foreach (var key in server.KeysAsync(_redis.GetDatabase().Database, pattern)) {
            keys.Add(key.ToString());
        }
        return keys;
    }

    private async Task WaitForEntriesAsync(int count) {
        for (var i = 0; i < 100; i++) {
            if ((await KeysAsync(EncryptedRedisDistributedCache.KeyPrefix + "*")).Count >= count) {
                return;
            }
            await Task.Delay(20);
        }
        Assert.Fail($"Expected {count} cache entries in Redis.");
    }

    [RedisFact]
    public async Task Redis_holds_only_hashed_keys_and_encrypted_values() {
        const string payloadMarker = "PAYLOAD-MARKER-7f3c";
        var halo = new HaloPsaReadCacheTests.FakeHalo {
            Body = JsonSerializer.Serialize(new {
                id = 987654,
                summary = payloadMarker,
                report = new { rows = new[] { new { summary = payloadMarker } } }
            })
        };
        using var cache = RedisCache();
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: cache);
        var user = await fixture.SignInAsync("halo_access_redis_user");
        fixture.ContextAccessor.HttpContext = user;
        var sessionId = (string)user.Items[Modules.Authentication.Services.McpAuthenticationService.McpSessionIdContextKey]!;

        await GetTicket(fixture, fixture.Factory, 987654);
        await ListTicketsQueryHandler.Handle(new ListTicketsQuery(5, Search: "needle-term"), fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await ExecuteQueryQueryHandler.Handle(
            new ExecuteQueryQuery("SELECT TOP 1 marker_column_abc FROM FAULTS WHERE Faultid = 987654"),
            fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 987654, Summary: "s")),
            fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        await GetTicket(fixture, fixture.Factory, 987654);
        await WaitForEntriesAsync(4);

        var db = _redis!.GetDatabase();
        var keys = await KeysAsync("halopsa:cache:*");
        string[] secrets = ["987654", "needle", "marker_column", "test.halopsa.com", sessionId, "halo_access", payloadMarker, "ticket"];

        Assert.Contains(keys, k => k.StartsWith(EncryptedRedisDistributedCache.KeyPrefix, StringComparison.Ordinal));
        Assert.Contains(keys, k => k.StartsWith(RedisCacheGenerations.KeyPrefix, StringComparison.Ordinal));
        var protector = _dp.CreateProtector(EncryptedRedisDistributedCache.ProtectorPurpose);
        foreach (var key in keys) {
            Assert.Matches("^halopsa:cache:[gv]:[0-9a-f]+$", key);
            byte[] raw = (await db.StringGetAsync(key))!;
            var text = Encoding.UTF8.GetString(raw);
            Assert.DoesNotContain(secrets, s => key.Contains(s, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(secrets, s => text.Contains(s, StringComparison.OrdinalIgnoreCase));
            if (key.StartsWith(EncryptedRedisDistributedCache.KeyPrefix, StringComparison.Ordinal)) {
                Assert.NotEmpty(protector.Unprotect(raw));
            } else {
                Assert.Matches("^[0-9A-F]{24}$", text);
            }
        }
    }

    [RedisFact]
    public async Task Replicas_share_entries_and_a_write_on_one_evicts_on_the_other() {
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        using var podA = RedisCache();
        using var podB = RedisCache();
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: podA);
        var factoryB = fixture.CreateFactory(podB);
        fixture.ContextAccessor.HttpContext = await fixture.SignInAsync("halo_access_shared");

        await GetTicket(fixture, fixture.Factory, 42);
        await WaitForEntriesAsync(1);
        await GetTicket(fixture, factoryB, 42);
        await GetTicket(fixture, factoryB, 42);
        Assert.Equal(1, halo.Calls);

        await UpdateTicketCommandHandler.Handle(
            new UpdateTicketCommand(new UpdateTicketRequest(Id: 42, Summary: "s")),
            fixture.Factory, fixture.ContextAccessor, CancellationToken.None);
        var afterWrite = await GetTicket(fixture, factoryB, 42);

        Assert.Equal(4, halo.Calls);
        Assert.Equal(4, afterWrite.Data.GetProperty("call").GetInt32());
    }

    [RedisFact]
    public async Task Users_are_isolated_in_the_shared_layer() {
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        using var podA = RedisCache();
        using var podB = RedisCache();
        await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: podA);
        var factoryB = fixture.CreateFactory(podB);
        HttpContext alice = await fixture.SignInAsync("halo_access_alice");
        HttpContext bob = await fixture.SignInAsync("halo_access_bob");

        fixture.ContextAccessor.HttpContext = alice;
        await GetTicket(fixture, fixture.Factory, 42);
        await WaitForEntriesAsync(1);
        fixture.ContextAccessor.HttpContext = bob;
        var bobs = await GetTicket(fixture, factoryB, 42);

        Assert.Equal(2, halo.Calls);
        Assert.Equal("halo_access_bob", bobs.Data.GetProperty("owner").GetString());
    }

    [RedisFact]
    public async Task Covered_reads_live_for_the_webhook_ttl_and_a_webhook_on_one_replica_evicts_on_the_other() {
        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, "s3cret");
        try {
            var options = HaloPsaReadCacheTests.Options("reference", "redis");
            var halo = new HaloPsaReadCacheTests.FakeHalo();
            using var podA = new HaloPsaReadCache(options, NullLoggerFactory.Instance, _redis, _dp);
            using var podB = new HaloPsaReadCache(options, NullLoggerFactory.Instance, _redis, _dp);
            await using var fixture = await HaloPsaTestHelpers.Fixture.CreateAsync(halo.Handler, readCache: podA);
            var factoryB = fixture.CreateFactory(podB);
            fixture.ContextAccessor.HttpContext = await fixture.SignInAsync("halo_access_covered");

            Task<GetClientResult> GetClient(Modules.HaloPsa.Services.HaloPsaClientFactory factory) =>
                GetClientQueryHandler.Handle(new GetClientQuery(70), factory, fixture.ContextAccessor, CancellationToken.None);

            await GetClient(fixture.Factory);
            await WaitForEntriesAsync(1);
            var key = Assert.Single(await KeysAsync(EncryptedRedisDistributedCache.KeyPrefix + "*"));
            var ttl = await _redis!.GetDatabase().KeyTimeToLiveAsync(key);
            Assert.InRange(ttl!.Value, TimeSpan.FromSeconds(800), TimeSpan.FromSeconds(900));

            await GetClient(factoryB);
            Assert.Equal(1, halo.Calls);

            await HaloPsaWebhookEndpoint.EvictAsync(podA, HaloPsaWebhookCoveredCacheTests.Tenant,
                Encoding.UTF8.GetBytes("""{"event":"client updated","object_id":70,"content":{}}"""), CancellationToken.None);
            await GetClient(factoryB);
            Assert.Equal(2, halo.Calls);
        } finally {
            Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, null);
        }
    }

    [RedisFact]
    public async Task A_raw_write_on_one_replica_evicts_only_its_resource_on_the_other() {
        using var podA = RedisCache();
        using var podB = RedisCache();
        await using var h = await RawApiHarness.CreateAsync(cache: podA);
        var clientB = await h.Fixture.CreateFactory(podB).CreateClientOrThrowAsync(null);
        string[] reads = ["/api/Tickets/5", "/api/Tickets/6", "/api/Client"];

        async Task ReadOnB() {
            foreach (var endpoint in reads) {
                await h.GetAsync(endpoint, client: clientB);
            }
        }

        await ReadOnB();
        await ReadOnB();
        await h.InvokeAsync("/api/Tickets", body: """{"id":5,"summary":"x"}""");
        await ReadOnB();

        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets/5"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Tickets/6"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Client"));
    }

    [RedisFact]
    public async Task A_typed_write_on_one_replica_evicts_raw_reads_on_the_other() {
        using var podA = RedisCache();
        using var podB = RedisCache();
        await using var h = await RawApiHarness.CreateAsync(cache: podA);
        var clientB = await h.Fixture.CreateFactory(podB).CreateClientOrThrowAsync(null);

        await h.GetAsync("/api/Tickets", client: clientB);
        await h.GetAsync("/api/Tickets", client: clientB);
        await CreateTicketCommandHandler.Handle(
            new CreateTicketCommand(new CreateTicketRequest { Summary = "new" }), h.Fixture.Factory, h.Fixture.ContextAccessor, CancellationToken.None);
        await h.GetAsync("/api/Tickets", client: clientB);

        Assert.Equal(2, h.Halo.Count("GET", "/api/Tickets"));
    }

    [RedisFact]
    public async Task A_webhook_on_one_replica_evicts_raw_reads_on_the_other() {
        using var podA = RedisCache();
        using var podB = RedisCache();
        await using var h = await RawApiHarness.CreateAsync(cache: podB);

        await h.GetAsync("/api/Client");
        await h.GetAsync("/api/Tickets/42");
        await h.GetAsync("/api/Client");
        await HaloPsaWebhookEndpoint.EvictAsync(podA, HaloPsaWebhookCoveredCacheTests.Tenant,
            Encoding.UTF8.GetBytes("""{"event":"client updated","object_id":70,"content":{}}"""), CancellationToken.None);
        await h.GetAsync("/api/Client");
        await h.GetAsync("/api/Tickets/42");

        Assert.Equal(2, h.Halo.Count("GET", "/api/Client"));
        Assert.Equal(1, h.Halo.Count("GET", "/api/Tickets/42"));
    }
}
