using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Tests.TestDoubles;

/// <summary>
/// An in-process MCP client that supports form elicitation and answers each prompt from a queue. <see cref="RunAsync"/>
/// calls a tool on the paired server, so the code under test gets the request's own <see cref="McpServer"/>.
/// </summary>
internal sealed class ElicitingMcpClient : IAsyncDisposable {
    private const string ToolName = "run";
    private readonly Pipe _toServer = new();
    private readonly Pipe _toClient = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<bool> _answers;
    private readonly McpServer _server;
    private Func<McpServer, CancellationToken, Task<string>> _body = (_, _) => Task.FromResult("");
    private Task _serverRun = Task.CompletedTask;
    private McpClient? _client;

    private ElicitingMcpClient(IEnumerable<bool> answers) {
        _answers = new ConcurrentQueue<bool>(answers);
        var tool = McpServerTool.Create(
            (McpServer server, CancellationToken cancellationToken) => _body(server, cancellationToken),
            new McpServerToolCreateOptions { Name = ToolName });
        _server = McpServer.Create(
            new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream()),
            new McpServerOptions { ToolCollection = [tool] });
    }

    public ConcurrentQueue<string> Prompts { get; } = new();
    public SemaphoreSlim ToolListChanges { get; } = new(0);

    /// <summary>Starts a client whose user answers the prompts in order; once the answers run out, the user cancels.</summary>
    public static async Task<ElicitingMcpClient> StartAsync(params bool[] answers) {
        var pair = new ElicitingMcpClient(answers);
        pair._serverRun = pair._server.RunAsync(pair._stop.Token);
        pair._client = await McpClient.CreateAsync(
            new StreamClientTransport(pair._toServer.Writer.AsStream(), pair._toClient.Reader.AsStream()),
            new McpClientOptions {
                Capabilities = new ClientCapabilities {
                    Elicitation = new ElicitationCapability { Form = new FormElicitationCapability() }
                },
                Handlers = new McpClientHandlers {
                    ElicitationHandler = pair.AnswerAsync,
                    NotificationHandlers = [new(NotificationMethods.ToolListChangedNotification, (_, _) => {
                        pair.ToolListChanges.Release();
                        return default;
                    })]
                }
            });
        return pair;
    }

    public async Task<string> RunAsync(Func<McpServer, CancellationToken, Task<string>> body) {
        _body = body;
        var result = await _client!.CallToolAsync(ToolName);
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        return result.IsError == true ? throw new InvalidOperationException(text) : text;
    }

    private ValueTask<ElicitResult> AnswerAsync(ElicitRequestParams? request, CancellationToken cancellationToken) {
        Prompts.Enqueue(request?.Message ?? "");
        if (!_answers.TryDequeue(out var confirm)) {
            return ValueTask.FromResult(new ElicitResult { Action = "cancel" });
        }
        return ValueTask.FromResult(new ElicitResult {
            Action = "accept",
            Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonSerializer.SerializeToElement(confirm) }
        });
    }

    public async ValueTask DisposeAsync() {
        if (_client is not null) {
            await _client.DisposeAsync();
        }
        await _stop.CancelAsync();
        await _toServer.Writer.CompleteAsync();
        await Task.WhenAny(_serverRun);
        await _server.DisposeAsync();
        _stop.Dispose();
        ToolListChanges.Dispose();
    }
}
