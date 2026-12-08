using HaloPsaMcp.Modules.Authentication.Services;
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

[Collection("TokenStoreRuntime")]
public sealed class RedisTokenStoreTests : IAsyncLifetime, IDisposable {
    internal static readonly string? ConnectionString = Environment.GetEnvironmentVariable("HALOPSA_TEST_REDIS");

    private ConnectionMultiplexer? _redis;
    private RedisTokenStore? _store;

    private RedisTokenStore Store => _store!;

    private static long InOneHour => DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();

    public async Task InitializeAsync() {
        if (string.IsNullOrWhiteSpace(ConnectionString)) {
            return;
        }
        _redis = await ConnectionMultiplexer.ConnectAsync(ConnectionString);
        var db = _redis.GetDatabase();
        await _redis.GetServer(_redis.GetEndPoints()[0]).FlushDatabaseAsync(db.Database);
        _store = new RedisTokenStore(_redis, DataProtectionProvider.Create("HaloPsaMcp.Tests"), NullLogger<RedisTokenStore>.Instance);
    }

    public async Task DisposeAsync() {
        if (_redis is not null) {
            await _redis.DisposeAsync();
        }
    }

    public void Dispose() => _store?.Dispose();

    [RedisFact]
    public async Task Created_session_can_be_read_validated_and_found_by_refresh_token() {
        var (access, refresh) = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        var entry = await Store.GetTokenAsync(access);
        Assert.Equal("halo_access", entry!.AccessToken);
        Assert.True(await Store.IsValidSessionAsync(access));
        Assert.Equal(access, (await Store.FindByRefreshTokenAsync(refresh))!.Value.Key);
        Assert.Equal(access, (await Store.GetDefaultSessionAsync())!.Value.Key);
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
        var (access, refresh) = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        Assert.True(await Store.InvalidateSessionAsync(access));

        Assert.False(await Store.IsValidSessionAsync(access));
        Assert.Null(await Store.FindByRefreshTokenAsync(refresh));
        Assert.Equal(0, await Store.GetSessionCountAsync());
    }

    [RedisFact]
    public async Task Rotating_the_refresh_token_retires_the_old_one() {
        var (access, oldRefresh) = await Store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        var newRefresh = await Store.RotateRefreshTokenAsync(access, "halo_access_2", "halo_refresh_2", InOneHour);

        Assert.Null(await Store.FindByRefreshTokenAsync(oldRefresh));
        Assert.Equal(access, (await Store.FindByRefreshTokenAsync(newRefresh))!.Value.Key);
        Assert.Equal("halo_access_2", (await Store.GetTokenAsync(access))!.AccessToken);
    }

    [RedisFact]
    public async Task Cancelled_lookup_throws() {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store.GetTokenAsync("mcp_any", cts.Token));
    }
}
