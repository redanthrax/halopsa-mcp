using HaloPsaMcp.Modules.HaloPsa.Events;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>
/// Standard MCP argument completion (<c>completion/complete</c>) for prompt arguments and resource template variables.
/// </summary>
internal static class McpCompletions {
    private const int MaxValues = 100;

    private static readonly string[] LookupKinds = [
        "status", "ticket_type", "outcome", "category", "priority", "team", "impact", "urgency"
    ];

    private static readonly string[] ReplyTones = [
        "concise", "friendly", "formal", "technical", "empathetic", "asking-for-diagnostics"
    ];

    internal static ValueTask<CompleteResult> HandleAsync(
        RequestContext<CompleteRequestParams> context, CancellationToken cancellationToken) {
        _ = cancellationToken;
        var request = context.Params;
        if (request is null) {
            return ValueTask.FromResult(Empty());
        }
        var services = context.Services ?? context.Server.Services;
        var toolsets = services?.GetService<McpToolsets>();
        var candidates = Candidates(request.Ref, request.Argument.Name, toolsets);
        return ValueTask.FromResult(Match(candidates, request.Argument.Value));
    }

    internal static CompleteResult Match(IEnumerable<string> candidates, string? query) {
        var needle = (query ?? "").Trim();
        var ranked = string.IsNullOrEmpty(needle)
            ? candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [.. candidates
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(v => v.Contains(needle, StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => v.StartsWith(needle, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(v => v, StringComparer.OrdinalIgnoreCase)];

        var page = ranked.Take(MaxValues).ToList();
        return new CompleteResult {
            Completion = new Completion {
                Values = page,
                Total = ranked.Count,
                HasMore = ranked.Count > page.Count
            }
        };
    }

    private static string[] Candidates(Reference? reference, string? argumentName, McpToolsets? toolsets) {
        if (reference is null || string.IsNullOrWhiteSpace(argumentName)) {
            return [];
        }
        var arg = argumentName.Trim();
        return reference switch {
            PromptReference { Name: var name } when toolsets is null || HaloPsaMcpPrompts.IsAllowed(name, toolsets) =>
                (name, arg) switch {
                    (HaloPsaMcpPrompts.TriageInboxName, "type") => EventInboxDeliveries.RecordTypes,
                    (HaloPsaMcpPrompts.DraftReplyName, "tone") => ReplyTones,
                    _ => []
                },
            ResourceTemplateReference { Uri: var uri } when toolsets is null || HaloPsaMcpResources.IsUriAllowed(uri, toolsets) =>
                (uri, arg) switch {
                    (HaloPsaMcpResources.LookupTemplate, "kind") => LookupKinds,
                    (HaloPsaMcpResources.SchemaErdTemplate, "domain") => HaloPsaMcpTools.ValidErdDomains,
                    _ => []
                },
            _ => []
        };
    }

    private static CompleteResult Empty() => new() {
        Completion = new Completion { Values = [], Total = 0, HasMore = false }
    };
}
