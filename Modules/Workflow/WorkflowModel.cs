using System.Text.Json;
using Anthropic;
using Anthropic.Models.Messages;

namespace HaloPsaMcp.Modules.Workflow;

internal abstract record WorkflowMessage;

internal sealed record WorkflowUserText(string Text) : WorkflowMessage;

/// <summary>An assistant turn echoed back as the provider returned it, so thinking blocks stay intact.</summary>
internal sealed record WorkflowAssistantTurn(object Content) : WorkflowMessage;

internal sealed record WorkflowToolResults(IReadOnlyList<WorkflowToolResult> Results) : WorkflowMessage;

internal sealed record WorkflowToolResult(string ToolUseId, string Content, bool IsError);

internal sealed record WorkflowToolCall(string Id, string Name, JsonElement Input);

internal sealed record WorkflowUsage(long Input, long Output, long CacheRead, long CacheWrite) {
    public long InputTotal => Input + CacheRead + CacheWrite;
    public long Total => InputTotal + Output;
}

internal sealed record WorkflowModelRequest(
    string Model, string Effort, int MaxTokens, string System, IReadOnlyList<WorkflowToolSpec> Tools, IReadOnlyList<WorkflowMessage> Messages);

internal sealed record WorkflowModelResponse(string StopReason, IReadOnlyList<WorkflowToolCall> ToolCalls, object AssistantContent, WorkflowUsage Usage);

internal sealed class WorkflowModelException : Exception {
    public WorkflowModelException() { }

    public WorkflowModelException(string message) : base(message) { }

    public WorkflowModelException(string message, Exception innerException) : base(message, innerException) { }
}

internal interface IWorkflowModelClient {
    Task<WorkflowModelResponse> CreateAsync(WorkflowModelRequest request, CancellationToken cancellationToken);
}

internal sealed class AnthropicWorkflowModelClient(AnthropicClient client) : IWorkflowModelClient {
    public async Task<WorkflowModelResponse> CreateAsync(WorkflowModelRequest request, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(request);
        var toolList = request.Tools.Select((t, index) => (ToolUnion)new Tool {
            Name = t.Name,
            Description = t.Description,
            CacheControl = index == request.Tools.Count - 1 ? new CacheControlEphemeral() : null,
            InputSchema = new InputSchema {
                Properties = t.Properties().ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value), StringComparer.Ordinal),
                Required = [.. t.RequiredFields]
            }
        }).ToList();
        var parameters = new MessageCreateParams {
            Model = request.Model,
            MaxTokens = request.MaxTokens,
            System = new List<TextBlockParam> { new() { Text = request.System, CacheControl = new CacheControlEphemeral() } },
            Tools = toolList,
            Messages = [.. request.Messages.Select(ToParam)],
            OutputConfig = request.Effort == WorkflowOptions.NoEffort ? null : new OutputConfig { Effort = ToEffort(request.Effort) }
        };
        var message = await client.Messages.Create(parameters, cancellationToken).ConfigureAwait(false);
        var calls = message.Content
            .Select(b => b.TryPickToolUse(out var use) ? use : null)
            .OfType<ToolUseBlock>()
            .Select(u => new WorkflowToolCall(u.ID, u.Name, JsonSerializer.SerializeToElement(u.Input)))
            .ToList();
        var usage = message.Usage;
        return new WorkflowModelResponse(
            message.StopReason?.Raw() ?? "",
            calls,
            message.Content.ToList(),
            new WorkflowUsage(usage.InputTokens, usage.OutputTokens, usage.CacheReadInputTokens ?? 0, usage.CacheCreationInputTokens ?? 0));
    }

    private static MessageParam ToParam(WorkflowMessage message) => message switch {
        WorkflowUserText text => new UserMessageParam { Content = text.Text },
        WorkflowAssistantTurn { Content: IEnumerable<ContentBlock> blocks } => new AssistantMessageParam {
            Content = blocks.Select(b => new ContentBlockParam(b.Json)).ToList()
        },
        WorkflowToolResults results => new UserMessageParam {
            Content = results.Results.Select(r => (ContentBlockParam)new ToolResultBlockParam {
                ToolUseID = r.ToolUseId, Content = r.Content, IsError = r.IsError
            }).ToList()
        },
        _ => throw new ArgumentException("unsupported workflow message", nameof(message))
    };

    private static Effort ToEffort(string effort) => effort switch {
        "low" => Anthropic.Models.Messages.Effort.Low,
        "high" => Anthropic.Models.Messages.Effort.High,
        "xhigh" => Anthropic.Models.Messages.Effort.Xhigh,
        "max" => Anthropic.Models.Messages.Effort.Max,
        _ => Anthropic.Models.Messages.Effort.Medium
    };
}
