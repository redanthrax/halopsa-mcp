using Anthropic;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Triggers;
using HaloPsaMcp.Modules.Workflow;

namespace HaloPsaMcp.Modules.Patterns;

internal sealed record PatternHub(
    PatternOptions Options,
    IPatternStore? Store,
    PatternHalo? Halo,
    PatternLearner? Learner,
    PatternMatcher? Matcher);

/// <summary>
/// Registers the PostgreSQL-backed AI pattern learning &amp; matching engine before MCP toolset setup (Priority 3).
/// </summary>
internal sealed class PatternsModuleRegistrar : IModuleRegistrar {
    public int Priority => 3;

    public void Register(IServiceCollection services, IConfiguration configuration) {
        var options = PatternOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        services.AddSingleton<PatternMetrics>();

        if (!options.Enabled) {
            services.AddSingleton(new PatternHub(options, null, null, null, null));
            services.AddSingleton(new PatternEventRouter(options, worker: null));
            return;
        }

        services.AddSingleton<IPatternStore>(sp => new PostgresPatternStore(options.PostgresConnection, Clock(sp)));
        services.AddSingleton(sp => new PatternHalo(
            sp.GetRequiredService<HaloPsaConfig>(), options, sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILoggerFactory>(), sp.GetService<HaloPsaReadCache>(), Clock(sp)));

        if (options.Provider != WorkflowOptions.AnthropicProvider) {
            services.AddHttpClient(OpenAiWorkflowModelClient.HttpClientName, client => {
                client.Timeout = TimeSpan.FromMinutes(5);
            });
        }

        services.AddSingleton(sp => CreateModelClient(sp, options));
        services.AddSingleton(sp => new PatternLearner(
            sp.GetRequiredService<IPatternStore>(),
            sp.GetRequiredService<PatternHalo>(),
            sp.GetRequiredService<PatternModelHandle>().Client,
            options,
            sp.GetRequiredService<PatternMetrics>(),
            Clock(sp),
            sp.GetRequiredService<ILogger<PatternLearner>>(),
            sp.GetService<IMcpResourceNotifier>()));
        services.AddSingleton(sp => new PatternMatcher(
            sp.GetRequiredService<IPatternStore>(),
            sp.GetRequiredService<PatternHalo>(),
            sp.GetRequiredService<PatternModelHandle>().Client,
            options,
            sp.GetRequiredService<PatternMetrics>(),
            sp.GetRequiredService<WorkflowHub>(),
            sp.GetRequiredService<TriggerOptions>(),
            sp.GetRequiredService<TriggerDispatcher>(),
            sp.GetRequiredService<AppConfig>(),
            sp.GetRequiredService<ApiPolicy>(),
            Clock(sp),
            sp.GetRequiredService<ILogger<PatternMatcher>>()));
        services.AddSingleton(sp => new PatternHub(
            options,
            sp.GetRequiredService<IPatternStore>(),
            sp.GetRequiredService<PatternHalo>(),
            sp.GetRequiredService<PatternLearner>(),
            sp.GetRequiredService<PatternMatcher>()));
        services.AddSingleton<PatternWorker>();
        services.AddSingleton<PatternEventRouter>();
        services.AddHostedService(sp => sp.GetRequiredService<PatternWorker>());
    }

    private static PatternModelHandle CreateModelClient(IServiceProvider sp, PatternOptions options) {
        if (options.Provider == WorkflowOptions.AnthropicProvider) {
            var anthropic = options.BaseUrl is { Length: > 0 } baseUrl
                ? new AnthropicClient { ApiKey = options.ApiKey, BaseUrl = baseUrl, MaxRetries = 2, Timeout = TimeSpan.FromMinutes(3) }
                : new AnthropicClient { ApiKey = options.ApiKey, MaxRetries = 2, Timeout = TimeSpan.FromMinutes(3) };
            return new PatternModelHandle(new AnthropicWorkflowModelClient(anthropic));
        }
        return new PatternModelHandle(new OpenAiWorkflowModelClient(
            sp.GetRequiredService<IHttpClientFactory>(), options.ToModelWorkflowOptions(), Clock(sp)));
    }

    private static TimeProvider Clock(IServiceProvider sp) => sp.GetService<TimeProvider>() ?? TimeProvider.System;

    internal sealed record PatternModelHandle(IWorkflowModelClient Client);
}
