using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Channel;

/// <summary>
/// <c>--channel</c> mode: a local stdio MCP server that Claude Code runs as a channel
/// (https://code.claude.com/docs/en/channels-reference). It polls the HTTP deployment's event inbox
/// and pushes one notification per new event. One-way: no tools and no permission relay.
/// </summary>
internal static class ChannelHost {
    internal const string Flag = "--channel";
    internal const string CapabilityName = "claude/channel";

    // Claude Code doesn't register a channel that negotiates 2026-07-28 or later, so stay on the initialize handshake.
    // https://code.claude.com/docs/en/mcp#push-messages-with-channels
    internal const string ProtocolVersion = "2025-11-25";

    public static async Task<int> RunAsync() {
        ChannelOptions options;
        try {
            options = ChannelOptions.FromConfiguration(new ConfigurationBuilder().AddEnvironmentVariables().Build());
        } catch (InvalidOperationException ex) {
            await Console.Error.WriteLineAsync("HaloPSA channel: " + ex.Message).ConfigureAwait(false);
            return 2;
        }
        using var host = Build(options);
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }

    internal static IHost Build(ChannelOptions options, Action<IServiceCollection>? configure = null) {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings {
            Args = [], DisableDefaults = true, ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Information);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("ModelContextProtocol", LogLevel.Warning);
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

        var services = builder.Services;
        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);
        var ready = new ChannelSessionReady();
        services.AddSingleton(ready);
        services.AddSingleton(new ChannelCursorStore(Path.Combine(options.DataDir, "cursor.json")));
        services.AddSingleton<ITokenCache>(_ => new ChannelTokenCache(options.DataDir));
        services.AddSingleton<IChannelSink, McpServerChannelSink>();
        services.AddSingleton<ChannelSignIn>();
        services.AddSingleton<IChannelEventSource>(sp => new RemoteChannelEventSource(
            options,
            sp.GetRequiredService<ITokenCache>(),
            sp.GetRequiredService<ChannelSignIn>().AuthorizeAsync,
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<ChannelPoller>();
        services.AddHostedService<ChannelPollingService>();
        services.AddMcpServer(o => ConfigureServer(o, ready))
            .WithStdioServerTransport();
        configure?.Invoke(services);
        return builder.Build();
    }

    internal static void ConfigureServer(McpServerOptions o, ChannelSessionReady ready) {
        o.ServerInfo = new Implementation {
            Name = "halopsa-channel", Version = typeof(ChannelHost).Assembly.GetName().Version?.ToString() ?? "0"
        };
        o.ProtocolVersion = ProtocolVersion;
        o.Capabilities = new ServerCapabilities {
            Experimental = new Dictionary<string, object> { [CapabilityName] = JsonSerializer.SerializeToElement(new { }) }
        };
        o.ServerInstructions = ChannelNotifications.Instructions;
        o.Handlers.NotificationHandlers = [
            new(NotificationMethods.InitializedNotification, (_, _) => {
                ready.Set();
                return ValueTask.CompletedTask;
            })
        ];
    }
}

internal sealed class ChannelSessionReady {
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Set() => _ready.TrySetResult();

    internal Task WaitAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);
}

internal sealed class McpServerChannelSink(McpServer server) : IChannelSink {
    private static readonly JsonSerializerOptions Json = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    public Task SendAsync(ChannelNotification notification, CancellationToken cancellationToken) =>
        server.SendNotificationAsync(ChannelNotifications.Method, new ChannelNotificationParams(notification.Content, notification.Meta), Json,
            cancellationToken);
}

internal sealed record ChannelNotificationParams(
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("meta")] IReadOnlyDictionary<string, string> Meta);

internal sealed class ChannelPollingService(
    ChannelPoller poller,
    ChannelSessionReady ready,
    ChannelOptions options,
    ILogger<ChannelPollingService> logger) : BackgroundService {
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        try {
            await ready.WaitAsync(stoppingToken).ConfigureAwait(false);
        } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            return;
        }
        logger.ChannelReady(options.ServerUrl, options.PollInterval.TotalSeconds, options.MaxPerPoll);
        await poller.RunAsync(stoppingToken).ConfigureAwait(false);
    }
}
