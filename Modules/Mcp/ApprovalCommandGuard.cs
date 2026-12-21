using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.Workflow;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>
/// Keeps MCP writes from creating or editing a ticket note that holds a workflow approval or rejection command,
/// unless the user confirms it, so a model can't answer a proposal by writing the note itself.
/// </summary>
internal static class ApprovalCommandGuard {
    internal const string Refusal =
        "Refused: the note contains a workflow command (a line 'approve WF-XXXXXX' or 'reject WF-XXXXXX') that applies or rejects " +
        "a proposal. Only a person can answer a proposal: confirm it in the client's prompt, type the note in HaloPSA, or use " +
        "halopsa_workflow_proposal_approve or halopsa_workflow_proposal_reject.";

    private const string Prompt =
        "This HaloPSA note contains a workflow command that applies or rejects a proposal (a line 'approve WF-XXXXXX' or " +
        "'reject WF-XXXXXX'). Save it only if you wrote that command yourself.";

    internal static bool IsActionsWrite(string endpoint, string method) {
        if (!string.Equals(method?.Trim(), "POST", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(endpoint)) {
            return false;
        }
        var segments = endpoint.Split('?', 2)[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var first = segments.Length > 0 && segments[0].Equals("api", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        return segments.Length > first && segments[first].Equals("Actions", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasCommand(JsonElement? body) =>
        body is { } value && value.ValueKind switch {
            JsonValueKind.Array => value.EnumerateArray().Any(item => HasCommand(item)),
            JsonValueKind.Object => value.EnumerateObject().Any(p =>
                (p.Name.Equals("note", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("note_html", StringComparison.OrdinalIgnoreCase))
                && p.Value.ValueKind == JsonValueKind.String && WorkflowApprovals.HasCommand(p.Value.GetString())),
            _ => false
        };

    /// <summary>Throws unless the write holds no command or the user confirms it.</summary>
    internal static async Task EnsureAllowedAsync(bool hasCommand, McpServer? server, CancellationToken cancellationToken) {
        if (!hasCommand) {
            return;
        }
        if (await McpInteractions.TryConfirmAsync(server, Prompt, cancellationToken).ConfigureAwait(false) != ElicitationOutcome.Confirmed) {
            throw new ToolInputException(Refusal);
        }
    }
}
