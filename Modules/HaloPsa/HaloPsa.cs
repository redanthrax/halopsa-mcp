using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.HaloPsa;

/// <summary>
/// HaloPSA module registration — API client and queries.
/// </summary>
internal class HaloPsaModuleRegistrar : IModuleRegistrar {
    public int Priority => 3;

    public void Register(IServiceCollection services, IConfiguration configuration) {
        services.AddSingleton<HaloPsaConfig>(sp => {
            var appConfig = sp.GetRequiredService<AppConfig>();
            return new HaloPsaConfig {
                Url = appConfig.HaloPsa.Url,
                ClientId = appConfig.HaloPsa.ClientId,
                ClientSecret = appConfig.HaloPsa.ClientSecret
            };
        });

        services.AddHttpClient("halopsa", c => {
            c.Timeout = TimeSpan.FromSeconds(McpToolLimits.HaloPsaRequestTimeoutSeconds);
            c.MaxResponseContentBufferSize = 32 * 1024 * 1024;
        });
        var attachmentOptions = AttachmentOptions.FromConfiguration(configuration);
        services.AddSingleton(attachmentOptions);
        services.AddHttpClient(AttachmentDownloader.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(McpToolLimits.HaloPsaRequestTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(AttachmentDownloader.CreateHandler);
        services.AddSingleton(sp => new AttachmentDownloader(sp.GetRequiredService<IHttpClientFactory>(), attachmentOptions));
        services.AddSingleton<HaloPsaTokenRefresher>(sp => new HaloPsaTokenRefresher(
            sp.GetRequiredService<HaloPsaConfig>(),
            sp.GetRequiredService<ITokenStore>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILogger<HaloPsaTokenRefresher>>(),
            sp.GetService<StackExchange.Redis.IConnectionMultiplexer>()));
        var cacheOptions = HaloPsaCacheOptions.FromConfiguration(configuration);
        services.AddSingleton(cacheOptions);
        services.AddSingleton(sp => new HaloPsaReadCache(
            cacheOptions,
            sp.GetRequiredService<ILoggerFactory>(),
            cacheOptions.IsEnabled && cacheOptions.Mode == HaloPsaCacheMode.Redis
                ? sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()
                : null,
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            sp.GetService<TimeProvider>()));
        AddEventInbox(services, configuration);
        services.AddScoped<HaloPsaClientFactory>();
        services.AddSingleton<SchemaCatalogService>();
        AddApiCatalog(services);
        AddRawApi(services, configuration);
    }

    private static void AddRawApi(IServiceCollection services, IConfiguration configuration) {
        var policyOptions = ApiPolicyOptions.FromConfiguration(configuration);
        services.AddSingleton(new ApiPolicy(policyOptions));
        services.AddSingleton<IApiConfirmationReplayStore>(sp =>
            sp.GetService<StackExchange.Redis.IConnectionMultiplexer>() is { } redis
                ? new RedisApiConfirmationReplayStore(redis, sp.GetService<TimeProvider>() ?? TimeProvider.System)
                : new MemoryApiConfirmationReplayStore(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton(sp => new ApiConfirmationTokens(
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            sp.GetRequiredService<IApiConfirmationReplayStore>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<IApiWriteConfirmer>(sp => new TokenApiWriteConfirmer(sp.GetRequiredService<ApiConfirmationTokens>()));
        services.AddSingleton(sp => new ApiRawAccess(
            sp.GetRequiredService<ApiCatalogService>(),
            sp.GetRequiredService<ApiCatalogOverlay>(),
            sp.GetRequiredService<ApiPolicy>(),
            sp.GetRequiredService<IApiWriteConfirmer>(),
            sp.GetRequiredService<ILogger<ApiRawAccess>>()));
    }

    private static void AddEventInbox(IServiceCollection services, IConfiguration configuration) {
        var options = EventInboxOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        services.AddSingleton<EventInboxMetrics>();
        services.AddSingleton<IEventInbox>(sp =>
            sp.GetService<StackExchange.Redis.IConnectionMultiplexer>() is { } redis
                ? new RedisEventInbox(redis, options, sp.GetService<TimeProvider>() ?? TimeProvider.System)
                : new MemoryEventInbox(options, sp.GetService<TimeProvider>() ?? TimeProvider.System));
    }

    private static void AddApiCatalog(IServiceCollection services) {
        services.AddSingleton(_ => ApiCatalogOptions.FromEnvironment());
        services.AddSingleton(_ => ApiCatalogOverlay.LoadEmbedded());
        services.AddSingleton<ApiCatalogService>();
        services.AddSingleton(sp => {
            var appConfig = sp.GetRequiredService<AppConfig>();
            return new ApiCatalogLoader(
                sp.GetRequiredService<ApiCatalogService>(),
                sp.GetRequiredService<ApiCatalogOverlay>(),
                () => CreateApiCatalogCache(sp, appConfig),
                sp.GetRequiredService<IHttpClientFactory>(),
                appConfig.HaloPsa.Url,
                sp.GetRequiredService<ApiCatalogOptions>(),
                sp.GetRequiredService<ILogger<ApiCatalogLoader>>(),
                sp.GetService<TimeProvider>());
        });
        services.AddHostedService(sp => new ApiCatalogHostedService(
            sp.GetRequiredService<ApiCatalogLoader>(),
            sp.GetRequiredService<ApiCatalogService>(),
            sp.GetRequiredService<ApiCatalogOptions>(),
            sp.GetService<TimeProvider>()));
    }

    private static IApiCatalogCache CreateApiCatalogCache(IServiceProvider sp, AppConfig appConfig) {
        var redis = sp.GetService<StackExchange.Redis.IConnectionMultiplexer>();
        if (redis is not null) {
            return new RedisApiCatalogCache(redis);
        }
        var tokenStorePath = string.IsNullOrWhiteSpace(appConfig.HaloPsa.TokenStorePath)
            ? "./data/tokens.json"
            : appConfig.HaloPsa.TokenStorePath;
        var directory = Path.GetDirectoryName(Path.GetFullPath(tokenStorePath)) ?? "./data";
        return new FileApiCatalogCache(Path.Join(directory, "api-catalog"));
    }
}
