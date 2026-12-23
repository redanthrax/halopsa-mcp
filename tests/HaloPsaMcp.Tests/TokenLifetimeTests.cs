using System.Text.Json;
using HaloPsaMcp.Modules.Authentication.Models;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class TokenLifetimeTests : IDisposable {
    private const string DataProtectionApp = "HaloPsaMcp.Tests.Lifetime";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-lifetime-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _clock = new();
    private readonly IDataProtectionProvider _dp = DataProtectionProvider.Create(DataProtectionApp);

    public TokenLifetimeTests() => Directory.CreateDirectory(_dir);

    public void Dispose() {
        try {
            Directory.Delete(_dir, recursive: true);
        } catch (IOException) {
        }
    }

    private string TokenPath => Path.Combine(_dir, "tokens.json");

    private static long InOneHour => DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();

    private FileTokenStore CreateStore() => new(
        new AppConfig {
            AuthBaseUrl = "http://localhost:3000",
            PublicBaseUrl = "http://localhost:3000",
            HttpPort = 3000,
            HaloPsa = new HaloPsaSettings {
                Url = "https://example.halopsa.com",
                ClientId = "test",
                TokenStorePath = TokenPath
            }
        },
        _dp,
        NullLogger<FileTokenStore>.Instance,
        _clock);

    [Fact]
    public async Task Access_token_stops_resolving_after_its_lifetime_but_the_session_stays() {
        using var store = CreateStore();
        var issued = await store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour, desktop: true);
        Assert.NotNull(await store.GetTokenAsync(issued.AccessToken));

        _clock.Advance(TimeSpan.FromMinutes(61));

        Assert.Null(await store.GetTokenAsync(issued.AccessToken));
        Assert.False(await store.IsValidSessionAsync(issued.AccessToken));
        Assert.NotNull(await store.GetSessionAsync(issued.SessionId));
        Assert.Equal(issued.SessionId, (await store.GetDefaultTokenAsync())?.SessionId);
    }

    [Fact]
    public async Task Redeeming_a_refresh_token_issues_a_new_pair_and_retires_the_old_one() {
        using var store = CreateStore();
        var first = await store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        var redemption = await store.RedeemRefreshTokenAsync(first.RefreshToken);

        Assert.Equal(RefreshRedemptionStatus.Rotated, redemption.Status);
        var second = redemption.Tokens!;
        Assert.Equal(first.SessionId, second.SessionId);
        Assert.NotEqual(first.AccessToken, second.AccessToken);
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        Assert.Null(await store.GetTokenAsync(first.AccessToken));
        Assert.NotNull(await store.GetTokenAsync(second.AccessToken));
    }

    [Fact]
    public async Task The_client_id_is_persisted_and_survives_rotation() {
        string sessionId;
        using (var store = CreateStore()) {
            var first = await store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour, "client-a");
            var unbound = await store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);
            Assert.Null((await store.GetSessionAsync(unbound.SessionId))!.ClientId);
            sessionId = (await store.RedeemRefreshTokenAsync(first.RefreshToken)).Session!.SessionId;
        }

        using var reloaded = CreateStore();
        Assert.Equal("client-a", (await reloaded.GetSessionAsync(sessionId))!.ClientId);
    }

    [Fact]
    public async Task Reusing_a_rotated_refresh_token_revokes_the_session() {
        using var store = CreateStore();
        var first = await store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);
        var second = (await store.RedeemRefreshTokenAsync(first.RefreshToken)).Tokens!;

        var replay = await store.RedeemRefreshTokenAsync(first.RefreshToken);

        Assert.Equal(RefreshRedemptionStatus.Reused, replay.Status);
        Assert.Null(await store.GetTokenAsync(second.AccessToken));
        Assert.Null(await store.GetSessionAsync(first.SessionId));
        Assert.Equal(RefreshRedemptionStatus.Unknown, (await store.RedeemRefreshTokenAsync(second.RefreshToken)).Status);
    }

    [Fact]
    public async Task Refresh_is_refused_once_the_session_is_older_than_the_maximum_age() {
        using var store = CreateStore();
        var issued = await store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour, desktop: true);

        _clock.Advance(TimeSpan.FromDays(30) + TimeSpan.FromMinutes(1));

        Assert.Equal(RefreshRedemptionStatus.SessionExpired, (await store.RedeemRefreshTokenAsync(issued.RefreshToken)).Status);
        Assert.Null(await store.GetSessionAsync(issued.SessionId));
        Assert.Null(await store.GetDefaultTokenAsync());
    }

    [Fact]
    public async Task Concurrent_redemptions_of_one_refresh_token_let_exactly_one_succeed() {
        using var store = CreateStore();
        var issued = await store.CreateSessionAsync("halo_access", "halo_refresh", InOneHour);

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => store.RedeemRefreshTokenAsync(issued.RefreshToken))));

        Assert.Single(results, r => r.Status == RefreshRedemptionStatus.Rotated);
        Assert.Contains(results, r => r.Status == RefreshRedemptionStatus.Reused);
        Assert.Null(await store.GetSessionAsync(issued.SessionId));
    }

    [Fact]
    public async Task Legacy_entry_is_migrated_on_load_and_its_refresh_token_works_once() {
        const string legacyAccess = "mcp_legacy_access_token_value";
        const string legacyRefresh = "mcr_legacy_refresh_token_value";
        var legacy = new Dictionary<string, object> {
            [legacyAccess] = new {
                access_token = "halo_access",
                refresh_token = "halo_refresh",
                expires_at = InOneHour,
                mcp_refresh_token = legacyRefresh
            }
        };
        var protector = _dp.CreateProtector("HaloPsaMcp.TokenStorage.v1");
        await File.WriteAllTextAsync(TokenPath, protector.Protect(JsonSerializer.Serialize(legacy)));

        using var store = CreateStore();

        var entry = await store.GetTokenAsync(legacyAccess);
        Assert.NotNull(entry);
        Assert.False(entry.IsLegacy);
        Assert.Equal(_clock.GetUtcNow().ToUnixTimeMilliseconds(), entry.CreatedAt);
        Assert.Equal(
            _clock.GetUtcNow().Add(TokenLifetime.AccessTokenTtl).ToUnixTimeMilliseconds(),
            entry.AccessExpiresAt);

        var persisted = await WaitForPersistedAsync(protector, json => !json.Contains(legacyAccess, StringComparison.Ordinal));
        Assert.DoesNotContain(legacyRefresh, persisted, StringComparison.Ordinal);

        var rotated = await store.RedeemRefreshTokenAsync(legacyRefresh);
        Assert.Equal(RefreshRedemptionStatus.Rotated, rotated.Status);
        Assert.Null(await store.GetTokenAsync(legacyAccess));
        Assert.Equal(RefreshRedemptionStatus.Reused, (await store.RedeemRefreshTokenAsync(legacyRefresh)).Status);
    }

    [Theory]
    [InlineData(null, 3600)]
    [InlineData("10", 300)]
    [InlineData("900", 900)]
    [InlineData("999999", 86400)]
    [InlineData("soon", 3600)]
    public void Access_token_lifetime_is_read_from_the_environment_and_clamped(string? value, int expectedSeconds) {
        var prior = Environment.GetEnvironmentVariable(TokenLifetime.AccessTokenTtlEnv);
        try {
            Environment.SetEnvironmentVariable(TokenLifetime.AccessTokenTtlEnv, value);
            Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), TokenLifetime.AccessTokenTtl);
        } finally {
            Environment.SetEnvironmentVariable(TokenLifetime.AccessTokenTtlEnv, prior);
        }
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData("0", 1)]
    [InlineData("90", 90)]
    [InlineData("1000", 365)]
    public void Session_max_age_is_read_from_the_environment_and_clamped(string? value, int expectedDays) {
        var prior = Environment.GetEnvironmentVariable(TokenLifetime.SessionMaxAgeEnv);
        try {
            Environment.SetEnvironmentVariable(TokenLifetime.SessionMaxAgeEnv, value);
            Assert.Equal(TimeSpan.FromDays(expectedDays), TokenLifetime.SessionMaxAge);
        } finally {
            Environment.SetEnvironmentVariable(TokenLifetime.SessionMaxAgeEnv, prior);
        }
    }

    private async Task<string> WaitForPersistedAsync(IDataProtector protector, Func<string, bool> condition) {
        for (var i = 0; i < 50; i++) {
            try {
                var json = protector.Unprotect(await File.ReadAllTextAsync(TokenPath));
                if (condition(json)) {
                    return json;
                }
            } catch (Exception ex) when (ex is IOException or System.Security.Cryptography.CryptographicException) {
            }
            await Task.Delay(50);
        }
        throw new Xunit.Sdk.XunitException("Token file never reached the expected state");
    }
}
