using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Workflow;

internal sealed record ProposalResult(WorkflowProposal? Proposal, string? Refusal);

/// <summary>The proposal note is the only thing the worker writes without an approval.</summary>
internal sealed class WorkflowProposer(
    IWorkflowStore store, WorkflowHalo halo, WorkflowPolicy policy, WorkflowOptions options, WorkflowMetrics metrics, TimeProvider clock,
    ILogger<WorkflowProposer> logger, IMcpResourceNotifier? notifier = null) {
    public async Task<ProposalResult> CreateAsync(WorkflowRunContext context, WorkflowRunResult run, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(run);
        var draft = run.Proposal ?? throw new ArgumentException("the run has no proposal", nameof(run));
        if (policy.CheckNote() is { } denied) {
            return new ProposalResult(null, denied);
        }
        var now = clock.GetUtcNow();
        var fresh = new WorkflowProposal {
            Id = ProposalIds.NewId(),
            Code = ProposalIds.NewCode(),
            TicketId = context.TicketId,
            EventId = context.EventId,
            Rule = context.Rule.Name,
            Model = run.Model,
            Reasoning = draft.Reasoning,
            Changes = draft.Changes,
            PrivateNote = draft.PrivateNote,
            DraftReply = draft.DraftReply,
            ContentHash = WorkflowProposal.Hash(context.TicketId, draft.Changes, draft.PrivateNote, draft.DraftReply, draft.Reasoning),
            TicketStatusId = HaloPsaJson.Int(context.Ticket, "status_id"),
            CreatedAt = now,
            ExpiresAt = now + options.ProposalTtl,
            Status = ProposalStatus.Pending
        };
        var created = await store.CreateAsync(halo.Tenant, fresh, cancellationToken).ConfigureAwait(false);
        if (created.CreatedAt == fresh.CreatedAt && created.ContentHash == fresh.ContentHash && created.NoteActionId is null) {
            metrics.ProposalCreated();
            logger.WorkflowProposalCreated(created.Id, created.Code, created.TicketId, created.Rule);
        }
        if (created.NoteActionId is null) {
            await PostNoteAsync(created, cancellationToken).ConfigureAwait(false);
        }
        if (notifier is not null) {
            await notifier.NotifyUpdatedAsync([HaloPsaMcpResources.WorkflowProposalsUri, HaloPsaMcpResources.TicketUri(created.TicketId)],
                cancellationToken).ConfigureAwait(false);
        }
        return new ProposalResult(created, null);
    }

    public async Task<ProposalResult> CreateExternalAsync(
        int ticketId,
        string rule,
        string source,
        string reasoning,
        ProposedChanges changes,
        string? privateNote,
        string? draftReply,
        string? eventId,
        int? ticketStatusId,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(changes);
        if (policy.CheckNote() is { } denied) {
            return new ProposalResult(null, denied);
        }
        var now = clock.GetUtcNow();
        var fresh = new WorkflowProposal {
            Id = ProposalIds.NewId(),
            Code = ProposalIds.NewCode(),
            TicketId = ticketId,
            EventId = string.IsNullOrWhiteSpace(eventId) ? "ext_" + ProposalIds.NewId() : eventId.Trim(),
            Rule = rule,
            Model = source,
            Reasoning = reasoning,
            Changes = changes,
            PrivateNote = privateNote,
            DraftReply = draftReply,
            ContentHash = WorkflowProposal.Hash(ticketId, changes, privateNote, draftReply, reasoning),
            TicketStatusId = ticketStatusId,
            CreatedAt = now,
            ExpiresAt = now + options.ProposalTtl,
            Status = ProposalStatus.Pending
        };
        var created = await store.CreateAsync(halo.Tenant, fresh, cancellationToken).ConfigureAwait(false);
        if (created.CreatedAt == fresh.CreatedAt && created.ContentHash == fresh.ContentHash && created.NoteActionId is null) {
            metrics.ProposalCreated();
            logger.WorkflowProposalCreated(created.Id, created.Code, created.TicketId, created.Rule);
        }
        if (created.NoteActionId is null) {
            await PostNoteAsync(created, cancellationToken).ConfigureAwait(false);
        }
        if (notifier is not null) {
            await notifier.NotifyUpdatedAsync([HaloPsaMcpResources.WorkflowProposalsUri, HaloPsaMcpResources.TicketUri(created.TicketId)],
                cancellationToken).ConfigureAwait(false);
        }
        return new ProposalResult(created, null);
    }

    public async Task EnsureNoteAsync(WorkflowProposal proposal, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(proposal);
        if (proposal.NoteActionId is null && policy.CheckNote() is null) {
            await PostNoteAsync(proposal, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PostNoteAsync(WorkflowProposal proposal, CancellationToken cancellationToken) {
        var serviceAgent = await halo.ServiceAgentIdAsync(cancellationToken).ConfigureAwait(false);
        var existing = await FindNoteAsync(proposal, serviceAgent, cancellationToken).ConfigureAwait(false);
        var actionId = existing ?? await halo.RunAsync(async client => {
            var result = await AddActionCommandHandler.ApplyAsync(client, new AddActionCommand(
                TicketId: proposal.TicketId,
                OutcomeId: options.NoteOutcomeId,
                Note: WorkflowNotes.Proposal(proposal),
                NewStatusId: null,
                HiddenFromUser: true,
                SendEmail: false), cancellationToken).ConfigureAwait(false);
            return HaloPsaJson.First(result.Data) is { } action ? HaloPsaJson.Int(action, "id") : null;
        }, cancellationToken).ConfigureAwait(false);
        if (actionId is { } id) {
            await store.SetNoteActionAsync(halo.Tenant, proposal.Id, id, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<int?> FindNoteAsync(WorkflowProposal proposal, int? serviceAgent, CancellationToken cancellationToken) {
        var actions = await WorkflowNotes.ActionsAsync(halo, proposal.TicketId, cancellationToken).ConfigureAwait(false);
        return actions
            .Where(a => serviceAgent is null || HaloPsaJson.Int(a, "who_agentid") == serviceAgent)
            .Where(a => WorkflowNotes.Text(a).Contains(WorkflowNotes.Marker(proposal.Code), StringComparison.Ordinal))
            .Select(a => HaloPsaJson.Int(a, "id"))
            .FirstOrDefault(id => id is > 0);
    }
}

internal sealed class WorkflowPolicy(ApiPolicy policy, HaloPsa.Catalog.ApiCatalogService catalogs) {
    public string? CheckNote() => Check("/Actions");

    public string? CheckExecution(WorkflowProposal proposal) {
        ArgumentNullException.ThrowIfNull(proposal);
        return (proposal.Changes.ChangesTicketFields ? Check("/Tickets") : null) ?? Check("/Actions");
    }

    private string? Check(string path) {
        var matches = catalogs.Catalog?.Match(path, "POST") ?? [];
        var op = matches.Count > 0 ? matches[0].Operation : new HaloPsa.Catalog.ApiOperation {
            Id = "POST " + path, Method = "POST", Path = path, Area = path.Trim('/'), Parameters = [],
            Body = HaloPsa.Catalog.ApiBody.None, Tier = HaloPsa.Catalog.ApiRiskTier.Write
        };
        var decision = policy.Evaluate(op, op.Tier);
        return decision.Action == ApiPolicyAction.Deny ? $"the write policy denies {op.Id}: {decision.Reason}" : null;
    }
}

internal static partial class WorkflowNotes {
    internal static string Marker(string code) => "Workflow proposal " + code;

    internal static string Proposal(WorkflowProposal p) {
        var html = new StringBuilder();
        html.Append("<p><strong>").Append(Encode(Marker(p.Code))).Append("</strong> (rule ").Append(Encode(p.Rule))
            .Append("). Nothing has been changed and nothing has been sent.</p>");
        var changes = Describe(p.Changes);
        if (changes.Count > 0) {
            html.Append("<p>Proposed changes:</p>").Append(List(changes));
        }
        if (p.PrivateNote is { } note) {
            html.Append("<p>Private note to add:</p><blockquote>").Append(Paragraphs(note)).Append("</blockquote>");
        }
        if (p.DraftReply is { } reply) {
            html.Append("<p>Draft reply (a draft only: it has not been sent and approving does not send it):</p><blockquote>")
                .Append(Paragraphs(reply)).Append("</blockquote>");
        }
        html.Append("<p>Reasoning: ").Append(Paragraphs(p.Reasoning)).Append("</p>");
        html.Append("<p>To apply it, add a private note whose only text is: approve ").Append(p.Code)
            .Append("<br>To reject it, add a private note: reject ").Append(p.Code)
            .Append("<br>It expires ").Append(p.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture))
            .Append(". Content hash ").Append(p.ContentHash[..12]).Append(".</p>");
        return html.ToString();
    }

    internal static string Applied(WorkflowProposal p, string approver) {
        var html = new StringBuilder();
        html.Append("<p><strong>Applied workflow proposal ").Append(p.Code).Append("</strong>, approved by ").Append(Encode(approver)).Append(".</p>");
        var changes = Describe(p.Changes);
        if (changes.Count > 0) {
            html.Append(List(changes));
        }
        if (p.PrivateNote is { } note) {
            html.Append("<p>").Append(Paragraphs(note)).Append("</p>");
        }
        return html.ToString();
    }

    internal static List<string> Describe(ProposedChanges c) {
        (string Label, object? Value)[] fields = [
            ("Category 1", c.Category1), ("Category 2", c.Category2), ("Category 3", c.Category3), ("Category 4", c.Category4),
            ("Priority id", c.PriorityId), ("Team", c.Team), ("Agent id", c.AgentId), ("Ticket type id", c.TicketTypeId),
            ("Outcome id", c.OutcomeId), ("Status id", c.NewStatusId)
        ];
        return [.. fields.Where(f => f.Value is not null)
            .Select(f => f.Label + ": " + Convert.ToString(f.Value, CultureInfo.InvariantCulture))];
    }

    private static string List(IEnumerable<string> items) => "<ul>" + string.Concat(items.Select(i => "<li>" + Encode(i) + "</li>")) + "</ul>";

    /// <summary>Model text is encoded, so it can't add links, images or markup to a note.</summary>
    private static string Paragraphs(string text) => string.Join("<br>", text.Split('\n').Select(l => Encode(l.TrimEnd('\r'))));

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    internal static async Task<IReadOnlyList<JsonElement>> ActionsAsync(WorkflowHalo halo, int ticketId, CancellationToken cancellationToken) {
        var data = await halo.GetAsync("/api/Actions", new Dictionary<string, string> {
            ["ticket_id"] = ticketId.ToString(CultureInfo.InvariantCulture),
            ["count"] = "100"
        }, cancellationToken).ConfigureAwait(false);
        return HaloPsaJson.Rows(data);
    }

    internal static string Text(JsonElement action) {
        var raw = HaloPsaJson.String(action, "note") ?? HaloPsaJson.String(action, "note_html") ?? "";
        var lines = HtmlBreaks().Replace(raw, "\n");
        return WebUtility.HtmlDecode(HtmlTags().Replace(lines, ""));
    }

    [GeneratedRegex("<br\\s*/?>|</p>|</div>|</li>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlBreaks();

    [GeneratedRegex("<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTags();
}
