using HaloPsaMcp.Modules;
using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class WolverineStartupTests : IDisposable {
    private readonly string? _priorApiCatalog = Environment.GetEnvironmentVariable("HALOPSA_API_CATALOG");

    public WolverineStartupTests() => Environment.SetEnvironmentVariable("HALOPSA_API_CATALOG", "off");

    public void Dispose() => Environment.SetEnvironmentVariable("HALOPSA_API_CATALOG", _priorApiCatalog);

    [Fact]
    public async Task Pre_generated_handlers_dispatch_in_static_mode() {
        using var _ = TokenStoreRuntimeTestReset.Scope.WithDefaultFallbackDisabled();
        var tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-wolverine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddSingleton(new AppConfig {
                AuthBaseUrl = "http://localhost:3000",
                PublicBaseUrl = "http://localhost:3000",
                HttpPort = 3000,
                HaloPsa = new HaloPsaSettings {
                    Url = "https://test.halopsa.com",
                    ClientId = "test-client",
                    TokenStorePath = Path.Combine(tempDir, "tokens.json")
                }
            });
            builder.Services.AddAllModules(builder.Configuration);
            builder.Services.AddHttpClient();
            builder.UseWolverine(WolverineConfiguration.Configure);

            using var host = builder.Build();
            await host.StartAsync();
            try {
                var bus = host.Services.GetRequiredService<IMessageBus>();

                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    bus.InvokeAsync<ListStatusesResult>(new ListStatusesQuery()));
            } finally {
                await host.StopAsync();
            }
        } finally {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task Bus_reads_go_through_the_read_cache_and_report_hits_to_the_caller() {
        using var _ = TokenStoreRuntimeTestReset.Scope.WithDefaultFallbackEnabled();
        var tempDir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-wolverine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var halo = new HaloPsaReadCacheTests.FakeHalo();
        try {
            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddSingleton(new AppConfig {
                AuthBaseUrl = "http://localhost:3000",
                PublicBaseUrl = "http://localhost:3000",
                HttpPort = 3000,
                HaloPsa = new HaloPsaSettings {
                    Url = "https://test.halopsa.com",
                    ClientId = "test-client",
                    TokenStorePath = Path.Combine(tempDir, "tokens.json")
                }
            });
            builder.Services.AddAllModules(builder.Configuration);
            builder.Services.AddHttpClient("halopsa").ConfigurePrimaryHttpMessageHandler(() => halo.Handler);
            builder.UseWolverine(WolverineConfiguration.Configure);

            using var host = builder.Build();
            await host.StartAsync();
            try {
                await host.Services.GetRequiredService<ITokenStore>().CreateSessionAsync(
                    "halo_access_desktop", "halo_refresh_desktop", DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());
                var bus = host.Services.GetRequiredService<IMessageBus>();
                using var observation = HaloPsaCacheObservation.Begin();

                await bus.InvokeAsync<ListStatusesResult>(new ListStatusesQuery(0));
                Assert.Null(observation.OldestHit);
                await bus.InvokeAsync<ListStatusesResult>(new ListStatusesQuery(0));

                Assert.Equal(1, halo.Calls);
                Assert.NotNull(observation.OldestHit);
            } finally {
                await host.StopAsync();
            }
        } finally {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
