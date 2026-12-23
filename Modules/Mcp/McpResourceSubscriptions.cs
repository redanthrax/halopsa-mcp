using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>Notifies subscribed MCP sessions when a resource's underlying HaloPSA data changes.</summary>
internal interface IMcpResourceNotifier {
    Task NotifyUpdatedAsync(IEnumerable<string> uris, CancellationToken cancellationToken);
}

/// <summary>
/// Tracks MCP resource subscriptions (<c>resources/subscribe</c>) per URI and emits
/// <c>notifications/resources/updated</c>. Dead sessions are evicted automatically; errors never propagate.
/// </summary>
internal sealed class McpResourceSubscriptionRegistry : IMcpResourceNotifier {
    private static readonly JsonSerializerOptions Json = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    internal const int MaxPerSession = 100;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<McpServer, byte>> _subscribers = new(StringComparer.Ordinal);

    internal int SubscriberCount(string uri) =>
        _subscribers.TryGetValue(uri, out var set) ? set.Count : 0;

    internal void Subscribe(McpServer server, string uri) {
        ArgumentNullException.ThrowIfNull(server);
        if (!(_subscribers.TryGetValue(uri, out var existing) && existing.ContainsKey(server))
            && _subscribers.Values.Count(s => s.ContainsKey(server)) >= MaxPerSession) {
            throw new McpException($"A session can subscribe to at most {MaxPerSession} resources.");
        }
        var set = _subscribers.GetOrAdd(uri, static _ => new ConcurrentDictionary<McpServer, byte>(ReferenceEqualityComparer.Instance));
        set[server] = 0;
    }

    internal void Unsubscribe(McpServer server, string uri) {
        ArgumentNullException.ThrowIfNull(server);
        if (_subscribers.TryGetValue(uri, out var set)) {
            set.TryRemove(server, out _);
            if (set.IsEmpty) {
                _subscribers.TryRemove(uri, out _);
            }
        }
    }

    public async Task NotifyUpdatedAsync(IEnumerable<string> uris, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(uris);
        var distinct = uris.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0 || _subscribers.IsEmpty) {
            return;
        }
        var tasks = new List<Task>();
        foreach (var uri in distinct) {
            if (!_subscribers.TryGetValue(uri, out var set) || set.IsEmpty) {
                continue;
            }
            var payload = new ResourceUpdatedNotificationParams { Uri = uri };
            foreach (var server in set.Keys) {
                tasks.Add(SendOneAsync(server, uri, set, payload, cancellationToken));
            }
        }
        if (tasks.Count > 0) {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    private async Task SendOneAsync(
        McpServer server, string uri, ConcurrentDictionary<McpServer, byte> set,
        ResourceUpdatedNotificationParams payload, CancellationToken cancellationToken) {
        try {
            await server.SendNotificationAsync(NotificationMethods.ResourceUpdatedNotification, payload, Json, cancellationToken)
                .ConfigureAwait(false);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            // Fail-open: a disconnected or stateless session must never break webhook or workflow execution.
            set.TryRemove(server, out _);
            if (set.IsEmpty) {
                _subscribers.TryRemove(uri, out _);
            }
        }
    }

    internal static ValueTask<EmptyResult> HandleSubscribeAsync(
        RequestContext<SubscribeRequestParams> context, CancellationToken cancellationToken) {
        _ = cancellationToken;
        var uri = context.Params?.Uri?.Trim();
        var services = context.Services ?? context.Server.Services
            ?? throw new InvalidOperationException("MCP subscribe request has no service provider.");
        var toolsets = services.GetRequiredService<McpToolsets>();
        if (string.IsNullOrWhiteSpace(uri) || !HaloPsaMcpResources.IsUriAllowed(uri, toolsets)) {
            throw new McpException($"Resource '{uri}' is not available on this deployment.");
        }
        services.GetRequiredService<McpResourceSubscriptionRegistry>().Subscribe(context.Server, uri);
        return ValueTask.FromResult(new EmptyResult());
    }

    internal static ValueTask<EmptyResult> HandleUnsubscribeAsync(
        RequestContext<UnsubscribeRequestParams> context, CancellationToken cancellationToken) {
        _ = cancellationToken;
        var uri = context.Params?.Uri?.Trim();
        if (!string.IsNullOrWhiteSpace(uri)) {
            var services = context.Services ?? context.Server.Services;
            services?.GetService<McpResourceSubscriptionRegistry>()?.Unsubscribe(context.Server, uri);
        }
        return ValueTask.FromResult(new EmptyResult());
    }
}
