using System.Globalization;
using System.Net;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace HaloPsaMcp.Modules.Channel;

internal sealed class RemoteChannelEventSource(
    ChannelOptions options,
    ITokenCache tokenCache,
    Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>> authorize,
    ILoggerFactory loggerFactory,
    HttpClient? httpClient = null) : IChannelEventSource, IAsyncDisposable {
    internal const string ListTool = "halopsa_events_list";

    private McpClient? _client;

    public async Task<ChannelEventPage> ListNewAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken) {
        try {
            _client ??= await ConnectAsync(cancellationToken).ConfigureAwait(false);
            var result = await _client.CallToolAsync(ListTool, new Dictionary<string, object?> {
                ["since"] = since.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                ["status"] = "new",
                ["limit"] = limit
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));
            return result.IsError == true
                ? throw new ChannelSourceException($"{ListTool} failed: {Truncate(text)}")
                : ChannelEventParser.Parse(text);
        } catch (Exception ex) when (IsSourceFailure(ex, cancellationToken)) {
            await ResetAsync().ConfigureAwait(false);
            throw ex as ChannelSourceException ?? new ChannelSourceException(ex.Message, ex);
        }
    }

    private static bool IsSourceFailure(Exception ex, CancellationToken cancellationToken) => ex switch {
        OperationCanceledException => !cancellationToken.IsCancellationRequested,
        ChannelSourceException or McpException or HttpRequestException or IOException or HttpListenerException
            or InvalidOperationException or TimeoutException => true,
        _ => false
    };

    private async Task<McpClient> ConnectAsync(CancellationToken cancellationToken) {
        var transportOptions = new HttpClientTransportOptions {
            Endpoint = options.ServerUrl,
            Name = "halopsa-channel",
            OAuth = new ClientOAuthOptions {
                RedirectUri = options.RedirectUri,
                TokenCache = tokenCache,
                AuthorizationCallbackHandler = authorize,
                DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "HaloPSA MCP channel" }
            }
        };
        var transport = httpClient is null
            ? new HttpClientTransport(transportOptions, loggerFactory)
            : new HttpClientTransport(transportOptions, httpClient, loggerFactory);
        return await McpClient.CreateAsync(transport, new McpClientOptions {
            ClientInfo = new Implementation { Name = "halopsa-mcp-channel", Version = typeof(ChannelOptions).Assembly.GetName().Version?.ToString() ?? "0" }
        }, loggerFactory, cancellationToken).ConfigureAwait(false);
    }

    private async Task ResetAsync() {
        var client = _client;
        _client = null;
        if (client is not null) {
            await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string Truncate(string text) => text.Length <= 300 ? text : text[..300];

    public ValueTask DisposeAsync() => new(ResetAsync());
}
