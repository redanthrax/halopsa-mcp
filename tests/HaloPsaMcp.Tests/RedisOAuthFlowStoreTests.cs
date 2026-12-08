using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class RedisOAuthFlowStoreTests : IAsyncLifetime {
    private ConnectionMultiplexer? _redis;
    private RedisOAuthFlowStore? _store;

    private RedisOAuthFlowStore Store => _store!;
    private IDatabase Db => _redis!.GetDatabase();

    private static long InTenMinutes => DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeMilliseconds();

    public async Task InitializeAsync() {
        if (string.IsNullOrWhiteSpace(RedisTokenStoreTests.ConnectionString)) {
            return;
        }
        _redis = await ConnectionMultiplexer.ConnectAsync(RedisTokenStoreTests.ConnectionString);
        await _redis.GetServer(_redis.GetEndPoints()[0]).FlushDatabaseAsync(Db.Database);
        _store = new RedisOAuthFlowStore(
            _redis, DataProtectionProvider.Create("HaloPsaMcp.Tests"), NullLogger<RedisOAuthFlowStore>.Instance);
    }

    public async Task DisposeAsync() {
        if (_redis is not null) {
            await _redis.DisposeAsync();
        }
    }

    [RedisFact]
    public async Task Completed_auth_is_encrypted_in_redis_and_round_trips() {
        Store.AddCompleted("code-1", new CompletedAuth {
            AccessToken = "halo_access_secret",
            RefreshToken = "halo_refresh_secret",
            ExpiresIn = 3600,
            ClientCodeChallenge = "challenge",
            Expires = InTenMinutes
        });

        var raw = (string?)await Db.StringGetAsync("halopsa:oauth:completed:code-1");
        Assert.NotNull(raw);
        Assert.DoesNotContain("halo_access_secret", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("halo_refresh_secret", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("{", raw, StringComparison.Ordinal);

        Assert.True(Store.TryRemoveCompleted("code-1", out var completed));
        Assert.Equal("halo_access_secret", completed!.AccessToken);
    }

    [RedisFact]
    public async Task Pending_auth_is_encrypted_in_redis_and_round_trips() {
        Store.AddPending("state-1", new PendingAuth {
            HaloPsaVerifier = "pkce_verifier_secret",
            ClientRedirectUri = "https://client.example/cb",
            ClientCodeChallenge = "challenge",
            ClientCode = "code",
            Expires = InTenMinutes
        });

        var raw = (string?)await Db.StringGetAsync("halopsa:oauth:pending:state-1");
        Assert.NotNull(raw);
        Assert.DoesNotContain("pkce_verifier_secret", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("{", raw, StringComparison.Ordinal);

        Assert.True(Store.TryRemovePending("state-1", out var pending));
        Assert.Equal("pkce_verifier_secret", pending!.HaloPsaVerifier);
    }

    [RedisFact]
    public async Task Plaintext_entries_are_not_accepted() {
        await Db.StringSetAsync("halopsa:oauth:completed:code-2",
            """{"AccessToken":"a","RefreshToken":"r","ExpiresIn":1,"ClientCodeChallenge":"c","Expires":1}""");

        Assert.False(Store.TryRemoveCompleted("code-2", out _));
    }
}
