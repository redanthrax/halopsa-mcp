using HaloPsaMcp.Modules;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("TokenStoreRuntime")]
public class WolverineStartupTests {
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
}
