using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Models;
using StackExchange.Redis;

namespace HaloPsaMcp.Modules.Triggers;

/// <summary>
/// Registers the open event &amp; cron trigger router before MCP toolset registration (Priority 3).
/// </summary>
internal sealed class TriggersModuleRegistrar : IModuleRegistrar {
    public int Priority => 3;

    public void Register(IServiceCollection services, IConfiguration configuration) {
        var options = TriggerOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        services.AddSingleton<TriggerMetrics>();
        services.AddSingleton<ITriggerDedupeStore>(sp =>
            sp.GetService<IConnectionMultiplexer>() is { } redis
                ? new RedisTriggerDedupeStore(redis)
                : new MemoryTriggerDedupeStore(Clock(sp)));
        services.AddHttpClient(TriggerDispatcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });
        services.AddSingleton(sp => new TriggerTicketReader(
            sp.GetRequiredService<HaloPsaConfig>(), options, sp.GetRequiredService<IHttpClientFactory>(), Clock(sp)));
        services.AddSingleton(sp => new TriggerDispatcher(
            options, sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<TriggerMetrics>(),
            Clock(sp), sp.GetRequiredService<ILogger<TriggerDispatcher>>()));
        services.AddSingleton(sp => new TriggerEventRouter(
            sp.GetRequiredService<AppConfig>(), options, sp.GetRequiredService<TriggerDispatcher>(),
            sp.GetRequiredService<ITriggerDedupeStore>(), sp.GetRequiredService<TriggerTicketReader>(),
            sp.GetRequiredService<TriggerMetrics>(), Clock(sp), sp.GetRequiredService<ILogger<TriggerEventRouter>>()));
        services.AddSingleton(sp => new TriggerSchedulerService(
            sp.GetRequiredService<AppConfig>(), sp.GetRequiredService<HaloPsaConfig>(), options,
            sp.GetRequiredService<ITriggerDedupeStore>(), sp.GetRequiredService<TriggerDispatcher>(),
            sp.GetRequiredService<TriggerMetrics>(), Clock(sp), sp.GetRequiredService<ILogger<TriggerSchedulerService>>()));

        if (options.Enabled) {
            services.AddHostedService(sp => sp.GetRequiredService<TriggerDispatcher>());
            if (options.HasEnabledSchedules) {
                services.AddHostedService(sp => sp.GetRequiredService<TriggerSchedulerService>());
            }
        }
    }

    private static TimeProvider Clock(IServiceProvider sp) => sp.GetService<TimeProvider>() ?? TimeProvider.System;
}
