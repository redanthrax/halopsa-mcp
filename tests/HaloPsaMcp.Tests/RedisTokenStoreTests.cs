using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;

namespace HaloPsaMcp.Tests;

internal sealed class RedisFactAttribute : FactAttribute {
    public RedisFactAttribute() {
        if (string.IsNullOrWhiteSpace(RedisTokenStoreTests.ConnectionString)) {
            Skip = "Set HALOPSA_TEST_REDIS (e.g. localhost:6379,allowAdmin=true,defaultDatabase=15) to run Redis tests.";
        }
    }
}

[Collection("ProcessState")]
public sealed class RedisTokenStoreTests : IAsyncLifetime, IDisposable {
    internal static readonly string? ConnectionString = Environment.GetEnvironmentVariable("HALOPSA_TEST_REDIS");

    private readonly IDataProtectionProvider _dp = DataProtectionProvider.Create("HaloPsaMcp.Tests");
    private readonly ManualTimeProvider _clock = new();
    private ConnectionMultiplexer? _redis;
    private RedisTokenStore? _store;

    private RedisTokenStore Store => _store!;
    private IDatabase Db => _redis!.GetDatabase();

    private static long InOneHour => DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();

    public async Task InitializeAsync() {
        if (string.IsNullOrWhiteSpace(ConnectionString)) {
            return;
        }
        _redis = await ConnectionMultiplexer.ConnectAsync(ConnectionString);
        var db = _redis.GetDatabase();
        await _redis.GetServer(_redis.GetEndPoints()[0]).FlushDatabaseAsync(db.Database);
        _store = new RedisTokenStore(_redis, _dp, NullLogger<RedisTokenStore>.Instance, _clock);
    }

    public async Task DisposeAsync() {
        if (_redis is not null) {
            await _redis.DisposeAsync();
        }
    }

    public void Dispose() => _store?.Dispose();

    [RedisFact]
    public async Task Created_session_can_be_read_validated_and_is_the_default() {
        var issued = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        var entry = await Store.GetTokenAsync(issued.AccessToken);
        Assert.Equal("halo_access", entry!.AccessToken);
        Assert.True(await Store.IsValidSessionAsync(issued.AccessToken));
        Assert.Equal(issued.SessionId, (await Store.GetDefaultTokenAsync())!.SessionId);
        Assert.Null(await Store.GetTokenAsync("mcp_unknown"));
    }

    [RedisFact]
    public async Task Counts_cover_every_indexed_session() {
        Assert.Equal(0, await Store.GetActiveSessionCountAsync());
        Assert.False(await Store.HasValidTokensAsync());

        for (var i = 0; i < 3; i++) {
            await Store.CreateSessionAsync($"halo_access_{i}", "halo_refresh", InOneHour);
        }

        Assert.Equal(3, await Store.GetSessionCountAsync());
        Assert.Equal(3, await Store.GetActiveSessionCountAsync());
        Assert.True(await Store.HasValidTokensAsync());
    }

    [RedisFact]
    public async Task Invalidated_session_is_gone() {
        var issued = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        Assert.True(await Store.InvalidateSessionAsync(issued.SessionId));

        Assert.False(await Store.IsValidSessionAsync(issued.AccessToken));
        Assert.Equal(RefreshRedemptionStatus.Unknown, (await Store.RedeemRefreshTokenAsync(issued.RefreshToken)).Status);
        Assert.Equal(0, await Store.GetSessionCountAsync());
    }

    [RedisFact]
    public async Task Access_token_stops_resolving_after_its_lifetime() {
        var issued = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        _clock.Advance(TimeSpan.FromMinutes(61));

        Assert.Null(await Store.GetTokenAsync(issued.AccessToken));
        Assert.NotNull(await Store.GetSessionAsync(issued.SessionId));
    }

    [RedisFact]
    public async Task Redeeming_rotates_both_tokens_and_reuse_revokes_the_session() {
        var first = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        var redemption = await Store.RedeemRefreshTokenAsync(first.RefreshToken);
        Assert.Equal(RefreshRedemptionStatus.Rotated, redemption.Status);
        var second = redemption.Tokens!;
        Assert.NotEqual(first.AccessToken, second.AccessToken);
        Assert.Null(await Store.GetTokenAsync(first.AccessToken));
        Assert.NotNull(await Store.GetTokenAsync(second.AccessToken));

        Assert.Equal(RefreshRedemptionStatus.Reused, (await Store.RedeemRefreshTokenAsync(first.RefreshToken)).Status);
        Assert.Null(await Store.GetTokenAsync(second.AccessToken));
        Assert.Null(await Store.GetSessionAsync(first.SessionId));
    }

    [RedisFact]
    public async Task The_client_id_is_stored_and_survives_rotation() {
        var first = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour, "client-a");
        var unbound = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        var redemption = await Store.RedeemRefreshTokenAsync(first.RefreshToken);

        Assert.Equal("client-a", redemption.Session!.ClientId);
        Assert.Equal("client-a", (await Store.GetSessionAsync(first.SessionId))!.ClientId);
        Assert.Null((await Store.GetSessionAsync(unbound.SessionId))!.ClientId);
    }

    [RedisFact]
    public async Task Refresh_is_refused_once_the_session_is_older_than_the_maximum_age() {
        var issued = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        _clock.Advance(TimeSpan.FromDays(31));

        Assert.Equal(RefreshRedemptionStatus.SessionExpired, (await Store.RedeemRefreshTokenAsync(issued.RefreshToken)).Status);
        Assert.Null(await Store.GetSessionAsync(issued.SessionId));
    }

    [RedisFact]
    public async Task Concurrent_redemptions_of_one_refresh_token_let_exactly_one_succeed() {
        var issued = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => Store.RedeemRefreshTokenAsync(issued.RefreshToken))));

        Assert.Single(results, r => r.Status == RefreshRedemptionStatus.Rotated);
    }

    [RedisFact]
    public async Task Session_keys_never_outlive_the_maximum_age() {
        var issued = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);
        _clock.Advance(TimeSpan.FromDays(20));
        await Store.UpdateSessionTokensAsync(issued.SessionId, "halo_access_2", "halo_refresh_2", InOneHour);

        var ttl = await Db.KeyTimeToLiveAsync("halopsa:mcp:session:" + issued.SessionId);

        Assert.NotNull(ttl);
        Assert.True(ttl <= TimeSpan.FromDays(10), $"TTL {ttl} extends past the session's maximum age");
    }

    [RedisFact]
    public async Task Redis_holds_token_hashes_only() {
        var first = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);
        var second = (await Store.RedeemRefreshTokenAsync(first.RefreshToken)).Tokens!;
        string[] secrets = [first.AccessToken, first.RefreshToken, second.AccessToken, second.RefreshToken];

        var dump = await DumpAsync();

        foreach (var secret in secrets) {
            Assert.DoesNotContain(secret, dump, StringComparison.Ordinal);
        }
        Assert.Contains("halopsa:mcp:access:" + SessionTokens.Hash(second.AccessToken), dump, StringComparison.Ordinal);
        Assert.Contains("halopsa:mcp:refresh:" + SessionTokens.Hash(second.RefreshToken), dump, StringComparison.Ordinal);
        Assert.Contains("halopsa:mcp:refresh-rotated:" + SessionTokens.Hash(first.RefreshToken), dump, StringComparison.Ordinal);

        var payload = await Db.StringGetAsync("halopsa:mcp:session:" + first.SessionId);
        var decrypted = _dp.CreateProtector("HaloPsaMcp.TokenStorage.v1").Unprotect((string)payload!);
        foreach (var secret in secrets) {
            Assert.DoesNotContain(secret, decrypted, StringComparison.Ordinal);
        }
    }

    [RedisFact]
    public async Task Legacy_raw_key_session_is_migrated_on_first_lookup() {
        var (legacyAccess, legacyRefresh) = await SeedLegacySessionAsync();

        var entry = await Store.GetTokenAsync(legacyAccess);

        Assert.NotNull(entry);
        Assert.False(entry.IsLegacy);
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeMilliseconds(), entry.CreatedAt);
        var dump = await DumpAsync();
        Assert.DoesNotContain(legacyAccess, dump, StringComparison.Ordinal);
        Assert.DoesNotContain(legacyRefresh, dump, StringComparison.Ordinal);
        Assert.Equal(entry.SessionId, (string?)await Db.StringGetAsync("halopsa:mcp:latest"));
        Assert.Equal(entry.SessionId, (await Store.GetDefaultTokenAsync())?.SessionId);

        Assert.Equal(RefreshRedemptionStatus.Rotated, (await Store.RedeemRefreshTokenAsync(legacyRefresh)).Status);
        Assert.Null(await Store.GetTokenAsync(legacyAccess));
        Assert.Equal(RefreshRedemptionStatus.Reused, (await Store.RedeemRefreshTokenAsync(legacyRefresh)).Status);
    }

    [RedisFact]
    public async Task Legacy_refresh_token_migrates_its_session_and_works_once() {
        var (legacyAccess, legacyRefresh) = await SeedLegacySessionAsync();

        var redemption = await Store.RedeemRefreshTokenAsync(legacyRefresh);

        Assert.Equal(RefreshRedemptionStatus.Rotated, redemption.Status);
        Assert.NotNull(await Store.GetTokenAsync(redemption.Tokens!.AccessToken));
        Assert.Null(await Store.GetTokenAsync(legacyAccess));
        var dump = await DumpAsync();
        Assert.DoesNotContain(legacyAccess, dump, StringComparison.Ordinal);
        Assert.DoesNotContain(legacyRefresh, dump, StringComparison.Ordinal);
        Assert.Equal(RefreshRedemptionStatus.Reused, (await Store.RedeemRefreshTokenAsync(legacyRefresh)).Status);
    }

    [RedisFact]
    public async Task Cancelled_lookup_throws() {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.GetTokenAsync("mcp_any", cts.Token));
    }

    private async Task<(string Access, string Refresh)> SeedLegacySessionAsync() {
        var legacyAccess = McpTokenGenerator.GenerateMcpToken();
        var legacyRefresh = McpTokenGenerator.GenerateMcpRefreshToken();
        var payload = new TokenEntryProtector(_dp).Protect(new UserTokenEntry {
            AccessToken = "halo_access",
            RefreshToken = "halo_refresh",
            ExpiresAt = InOneHour,
            LegacyMcpRefreshToken = legacyRefresh
        });
        await Db.StringSetAsync("halopsa:mcp:session:" + legacyAccess, payload, TimeSpan.FromDays(30));
        await Db.StringSetAsync("halopsa:mcp:refresh:" + legacyRefresh, legacyAccess, TimeSpan.FromDays(30));
        await Db.SetAddAsync("halopsa:mcp:session-index", legacyAccess);
        await Db.StringSetAsync("halopsa:mcp:latest", legacyAccess);
        return (legacyAccess, legacyRefresh);
    }

    private async Task<string> DumpAsync() {
        var server = _redis!.GetServer(_redis.GetEndPoints()[0]);
        var lines = new List<string>();
        await foreach (var key in server.KeysAsync(Db.Database)) {
            lines.Add(key!);
            var type = await Db.KeyTypeAsync(key);
            if (type == RedisType.String) {
                lines.Add((string?)await Db.StringGetAsync(key) ?? "");
            } else if (type == RedisType.Set) {
                lines.AddRange((await Db.SetMembersAsync(key)).Select(m => (string)m!));
            }
        }
        return string.Join('\n', lines);
    }
}
