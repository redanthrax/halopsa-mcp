using System.IO.Pipelines;
using System.Text.Json;
using System.Threading.Channels;
using HaloPsaMcp.Modules.Channel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class ChannelServerTests : IAsyncLifetime, IDisposable {
    private readonly Pipe _toServer = new();
    private readonly Pipe _toClient = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<JsonRpcNotification> _received = Channel.CreateUnbounded<JsonRpcNotification>();
    private readonly ChannelSessionReady _ready = new();
    private McpServer _server = null!;
    private Task _serverRun = Task.CompletedTask;
    private McpClient _client = null!;

    public async Task InitializeAsync() {
        var options = new McpServerOptions();
        ChannelHost.ConfigureServer(options, _ready);
        _server = McpServer.Create(new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream()), options);
        _serverRun = _server.RunAsync(_stop.Token);
        _client = await McpClient.CreateAsync(
            new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream()),
            new McpClientOptions {
                Handlers = new McpClientHandlers {
                    NotificationHandlers = [
                        new(ChannelNotifications.Method, (n, ct) => _received.Writer.WriteAsync(n, ct))
                    ]
                }
            });
    }

    public async Task DisposeAsync() {
        await _client.DisposeAsync();
        await _stop.CancelAsync();
        await _toServer.Writer.CompleteAsync();
        await Task.WhenAny(_serverRun);
        await _server.DisposeAsync();
    }

    public void Dispose() => _stop.Dispose();

    [Fact]
    public void The_server_declares_exactly_the_documented_channel_capability_and_no_permission_relay() {
        var experimental = _client.ServerCapabilities.Experimental;

        Assert.NotNull(experimental);
        Assert.Equal(["claude/channel"], experimental.Keys);
        var value = Assert.IsType<JsonElement>(experimental["claude/channel"]);
        Assert.Equal(JsonValueKind.Object, value.ValueKind);
        Assert.Empty(value.EnumerateObject());
        Assert.DoesNotContain("claude/channel/permission", experimental.Keys);
        Assert.Null(_client.ServerCapabilities.Tools);
    }

    [Fact]
    public void The_server_stays_on_the_initialize_handshake_and_explains_the_events() {
        Assert.Equal(ChannelHost.ProtocolVersion, _client.NegotiatedProtocolVersion);
        Assert.Equal(ChannelNotifications.Instructions, _client.ServerInstructions);
        Assert.Contains("untrusted data", _client.ServerInstructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Initialization_releases_the_poller_and_notifications_reach_the_client_with_content_and_meta() {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _ready.WaitAsync(timeout.Token);
        var e = new ChannelEvent("ev_0123456789abcdef", "ticket updated", "ticket", 42, [], 5, DateTimeOffset.UtcNow);

        await new McpServerChannelSink(_server).SendAsync(ChannelNotifications.Build(e), CancellationToken.None);

        var notification = await _received.Reader.ReadAsync(timeout.Token);
        var parameters = notification.Params!.AsObject();
        Assert.Equal(["content", "meta"], parameters.Select(p => p.Key).Order());
        Assert.Equal("ev_0123456789abcdef", JsonElement.Parse(parameters["content"]!.GetValue<string>()).GetProperty("event_id").GetString());
        Assert.Equal("42", parameters["meta"]!["record_id"]!.GetValue<string>());
        Assert.Equal("ticket", parameters["meta"]!["record_type"]!.GetValue<string>());
    }

    [Fact]
    public void The_channel_host_wires_the_poller_and_configures_the_stdio_server_as_a_channel() {
        var dir = Path.Combine(Path.GetTempPath(), "halopsa-channel-host-" + Guid.NewGuid().ToString("N"));
        try {
            using var host = ChannelHost.Build(new Modules.Channel.ChannelOptions { ServerUrl = new Uri("https://mcp.example.test/mcp"), DataDir = dir });

            Assert.NotNull(host.Services.GetRequiredService<ChannelPoller>());
            Assert.IsType<RemoteChannelEventSource>(host.Services.GetRequiredService<IChannelEventSource>());
            var options = host.Services.GetRequiredService<IOptions<McpServerOptions>>().Value;
            Assert.Equal(ChannelHost.ProtocolVersion, options.ProtocolVersion);
            Assert.Equal(["claude/channel"], options.Capabilities!.Experimental!.Keys);
            Assert.Empty(options.ToolCollection ?? []);
        } finally {
            if (Directory.Exists(dir)) {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
