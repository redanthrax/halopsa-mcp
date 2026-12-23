using System.IO.Pipelines;
using HaloPsaMcp.Modules.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class McpResourceSubscriptionTests {
    [Fact]
    public async Task A_session_can_only_hold_so_many_subscriptions() {
        await using var server = McpServer.Create(
            new StreamServerTransport(new Pipe().Reader.AsStream(), new Pipe().Writer.AsStream()), new McpServerOptions());
        var registry = new McpResourceSubscriptionRegistry();
        for (var i = 0; i < McpResourceSubscriptionRegistry.MaxPerSession; i++) {
            registry.Subscribe(server, $"halopsa://tickets/{i}");
        }

        registry.Subscribe(server, "halopsa://tickets/0");
        Assert.Throws<McpException>(() => registry.Subscribe(server, "halopsa://tickets/9999"));

        registry.Unsubscribe(server, "halopsa://tickets/0");
        registry.Subscribe(server, "halopsa://tickets/9999");
    }
}
