using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Tests.TestDoubles;
using StackExchange.Redis;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class RedisEventInboxTests : IAsyncLifetime {
    private readonly ManualTimeProvider _clock = new();
    private ConnectionMultiplexer? _redis;
    private ConnectionMultiplexer? _otherReplica;

    public async Task InitializeAsync() {
        if (string.IsNullOrWhiteSpace(RedisTokenStoreTests.ConnectionString)) {
            return;
        }
        _redis = await ConnectionMultiplexer.ConnectAsync(RedisTokenStoreTests.ConnectionString);
        _otherReplica = await ConnectionMultiplexer.ConnectAsync(RedisTokenStoreTests.ConnectionString);
        await _redis.GetServer(_redis.GetEndPoints()[0]).FlushDatabaseAsync(_redis.GetDatabase().Database);
    }

    public async Task DisposeAsync() {
        if (_redis is not null) {
            await _redis.DisposeAsync();
        }
        if (_otherReplica is not null) {
            await _otherReplica.DisposeAsync();
        }
    }

    private RedisEventInbox Inbox(ConnectionMultiplexer? redis = null) => new(redis ?? _redis!, EventInboxContract.Options, _clock);

    [RedisFact]
    public Task Delivery_becomes_an_entry_with_ids_only() => EventInboxContract.Stores_ids_only(Inbox());

    [RedisFact]
    public Task Retried_deliveries_are_deduped() => EventInboxContract.Dedupes_on_delivery_id(Inbox());

    [RedisFact]
    public Task Old_and_excess_entries_are_trimmed() => EventInboxContract.Trims_to_retention_and_max(Inbox(), _clock);

    [RedisFact]
    public Task Claim_and_complete_follow_the_claimer() => EventInboxContract.Claims_and_completes(Inbox());

    [RedisFact]
    public Task Expired_claims_return_to_new() => EventInboxContract.Expired_claims_return_to_new(Inbox(), _clock);

    [RedisFact]
    public Task Entries_are_scoped_by_tenant() => EventInboxContract.Scopes_by_tenant(Inbox());

    [RedisFact]
    public Task Lists_filter_and_run_oldest_first() => EventInboxContract.Filters_and_orders_oldest_first(Inbox(), _clock);

    [RedisFact]
    public Task Concurrent_claims_from_two_replicas_have_one_winner() =>
        EventInboxContract.Concurrent_claims_have_one_winner(Inbox(), Inbox(_otherReplica));

    [RedisFact]
    public async Task A_retry_reaching_another_replica_is_deduped() {
        await EventInboxContract.AppendAsync(Inbox(), EventInboxContract.Delivery("cross-1"));

        var retry = await EventInboxContract.AppendAsync(Inbox(_otherReplica), EventInboxContract.Delivery("cross-1"));

        Assert.Equal(new EventAppendResult(0, 1, 0), retry);
    }

    [RedisFact]
    public async Task Keys_hold_no_tenant_url_or_delivery_content() {
        await EventInboxContract.AppendAsync(Inbox(), EventInboxContract.Delivery("k-1"));
        var server = _redis!.GetServer(_redis.GetEndPoints()[0]);
        var db = _redis.GetDatabase();

        var keys = new List<string>();
        await foreach (var key in server.KeysAsync(db.Database, RedisEventInbox.KeyPrefix + "*")) {
            keys.Add(key.ToString());
        }
        var values = new List<string>();
        foreach (var key in keys.Where(k => k.Contains(":e:", StringComparison.Ordinal))) {
            values.AddRange((await db.HashGetAllAsync(key)).Select(h => h.Name + "=" + h.Value));
        }

        Assert.NotEmpty(keys);
        Assert.DoesNotContain(keys, k => k.Contains("halopsa.example", StringComparison.Ordinal) || k.Contains("k-1", StringComparison.Ordinal));
        Assert.NotEmpty(values);
        Assert.DoesNotContain(values, v => v.Contains("MARKER", StringComparison.Ordinal));
        Assert.All(keys.Where(k => k.Contains(":e:", StringComparison.Ordinal)),
            k => Assert.True(db.KeyTimeToLive(k) > TimeSpan.Zero, k));
    }
}
