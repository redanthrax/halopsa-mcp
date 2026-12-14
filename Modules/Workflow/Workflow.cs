using Anthropic;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Workflow;

internal sealed record WorkflowHub(
    WorkflowOptions Options,
    IWorkflowStore? Store,
    WorkflowExecutor? Executor,
    WorkflowHalo? Halo,
    WorkflowProposer? Proposer = null);

internal sealed class WorkflowModuleRegistrar : IModuleRegistrar {
    public int Priority => 5;

    public void Register(IServiceCollection services, IConfiguration configuration) {
        var options = WorkflowOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        services.AddSingleton<WorkflowMetrics>();
        if (!options.Enabled && !options.ProposalsEnabled) {
            services.AddSingleton(new WorkflowHub(options, null, null, null));
            return;
        }

        services.AddSingleton<IWorkflowStore>(sp =>
            sp.GetService<StackExchange.Redis.IConnectionMultiplexer>() is { } redis
                ? new RedisWorkflowStore(redis, options, Clock(sp))
                : new MemoryWorkflowStore(Clock(sp)));
        services.AddSingleton(sp => new WorkflowTokenProvider(
            sp.GetRequiredService<HaloPsaConfig>(), options, sp.GetRequiredService<IHttpClientFactory>(), Clock(sp),
            sp.GetRequiredService<ILogger<WorkflowTokenProvider>>()));
        services.AddSingleton(sp => new WorkflowHalo(
            sp.GetRequiredService<HaloPsaConfig>(), options, sp.GetRequiredService<WorkflowTokenProvider>(),
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ILoggerFactory>(), sp.GetService<HaloPsaReadCache>()));
        if (options.Enabled) {
            if (options.Provider == WorkflowOptions.AnthropicProvider) {
                services.AddSingleton(_ => options.BaseUrl is { Length: > 0 } baseUrl
                    ? new AnthropicClient {
                        ApiKey = options.ApiKey,
                        BaseUrl = baseUrl,
                        MaxRetries = 2,
                        Timeout = TimeSpan.FromMinutes(5)
                    }
                    : new AnthropicClient {
                        ApiKey = options.ApiKey,
                        MaxRetries = 2,
                        Timeout = TimeSpan.FromMinutes(5)
                    });
                services.AddSingleton<IWorkflowModelClient>(sp => new AnthropicWorkflowModelClient(sp.GetRequiredService<AnthropicClient>()));
            } else {
                services.AddHttpClient(OpenAiWorkflowModelClient.HttpClientName, client => {
                    client.Timeout = TimeSpan.FromMinutes(5);
                });
                services.AddSingleton<IWorkflowModelClient>(sp => new OpenAiWorkflowModelClient(
                    sp.GetRequiredService<IHttpClientFactory>(), options, Clock(sp)));
            }
            services.AddSingleton(sp => new WorkflowAgent(
                sp.GetRequiredService<IWorkflowModelClient>(), sp.GetRequiredService<WorkflowHalo>(), options, sp.GetRequiredService<ILogger<WorkflowAgent>>()));
        }
        services.AddSingleton(sp => new WorkflowPolicy(sp.GetRequiredService<ApiPolicy>(), sp.GetRequiredService<ApiCatalogService>()));
        services.AddSingleton(sp => new WorkflowProposer(
            sp.GetRequiredService<IWorkflowStore>(), sp.GetRequiredService<WorkflowHalo>(), sp.GetRequiredService<WorkflowPolicy>(), options,
            sp.GetRequiredService<WorkflowMetrics>(), Clock(sp), sp.GetRequiredService<ILogger<WorkflowProposer>>(),
            sp.GetService<IMcpResourceNotifier>()));
        services.AddSingleton(sp => new WorkflowExecutor(
            sp.GetRequiredService<IWorkflowStore>(), sp.GetRequiredService<WorkflowHalo>(), sp.GetRequiredService<WorkflowPolicy>(), options,
            sp.GetRequiredService<WorkflowMetrics>(), sp.GetRequiredService<ILogger<WorkflowExecutor>>(),
            sp.GetService<IMcpResourceNotifier>()));
        services.AddSingleton(sp => new WorkflowApprovals(
            sp.GetRequiredService<IWorkflowStore>(), sp.GetRequiredService<WorkflowHalo>(), sp.GetRequiredService<WorkflowExecutor>(), options,
            sp.GetRequiredService<ILogger<WorkflowApprovals>>()));
        services.AddSingleton(sp => new WorkflowEventProcessor(
            sp.GetRequiredService<IEventInbox>(), sp.GetRequiredService<IWorkflowStore>(), sp.GetRequiredService<WorkflowHalo>(),
            sp.GetService<WorkflowAgent>(), sp.GetRequiredService<WorkflowProposer>(), sp.GetRequiredService<WorkflowApprovals>(),
            options, sp.GetRequiredService<WorkflowMetrics>(), Clock(sp), sp.GetRequiredService<ILogger<WorkflowEventProcessor>>()));
        services.AddSingleton(sp => new WorkflowHub(
            options, sp.GetRequiredService<IWorkflowStore>(), sp.GetRequiredService<WorkflowExecutor>(),
            sp.GetRequiredService<WorkflowHalo>(), sp.GetRequiredService<WorkflowProposer>()));
        services.AddSingleton(sp => new WorkflowWorker(
            sp.GetRequiredService<IEventInbox>(), sp.GetRequiredService<IWorkflowStore>(), sp.GetRequiredService<WorkflowHalo>(),
            sp.GetRequiredService<WorkflowEventProcessor>(), options, sp.GetRequiredService<WorkflowMetrics>(), Clock(sp),
            sp.GetRequiredService<ILogger<WorkflowWorker>>()));
        services.AddHostedService(sp => sp.GetRequiredService<WorkflowWorker>());
    }

    private static TimeProvider Clock(IServiceProvider sp) => sp.GetService<TimeProvider>() ?? TimeProvider.System;
}
