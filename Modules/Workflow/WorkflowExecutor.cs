using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Handlers.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Models;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.Workflow;

internal enum ExecutionOutcome {
    Executed,
    Failed,
    NotFound,
    AlreadyDecided,
    Expired,
    HashMismatch
}

internal sealed record ExecutionResult(ExecutionOutcome Outcome, WorkflowProposal? Proposal, string Message);

/// <summary>A proposal that reaches executing is never started again, even if applying it fails part-way.</summary>
internal sealed class WorkflowExecutor(
    IWorkflowStore store, WorkflowHalo halo, WorkflowPolicy policy, WorkflowOptions options, WorkflowMetrics metrics,
    ILogger<WorkflowExecutor> logger, IMcpResourceNotifier? notifier = null) {
    public async Task<ExecutionResult> ApproveAsync(string idOrCode, string approver, string? expectedHash, CancellationToken cancellationToken) {
        var tenant = halo.Tenant;
        if (await store.GetAsync(tenant, idOrCode, cancellationToken).ConfigureAwait(false) is not { } proposal) {
            return new(ExecutionOutcome.NotFound, null, $"No workflow proposal {idOrCode}.");
        }
        if (proposal.Status == ProposalStatus.Pending && proposal.ComputeHash() != proposal.ContentHash) {
            var failed = await store.TransitionAsync(tenant, proposal.Id, ProposalStatus.Pending, ProposalStatus.Failed, approver,
                "content doesn't match its hash", null, cancellationToken).ConfigureAwait(false);
            metrics.ExecutionFailed();
            return new(ExecutionOutcome.HashMismatch, failed.Proposal, "The proposal's stored content doesn't match its hash; it was not applied.");
        }
        var begin = await store.TransitionAsync(tenant, proposal.Id, ProposalStatus.Pending, ProposalStatus.Executing, approver, null,
            expectedHash, cancellationToken).ConfigureAwait(false);
        switch (begin.Outcome) {
            case TransitionOutcome.Done:
                break;
            case TransitionOutcome.Expired:
                metrics.ProposalExpired();
                return new(ExecutionOutcome.Expired, begin.Proposal, $"Proposal {proposal.Code} expired; it was not applied.");
            case TransitionOutcome.HashMismatch:
                return new(ExecutionOutcome.HashMismatch, begin.Proposal,
                    $"content_hash doesn't match proposal {proposal.Code}; list proposals again and approve the content you reviewed.");
            case TransitionOutcome.NotFound:
                return new(ExecutionOutcome.NotFound, null, $"No workflow proposal {idOrCode}.");
            default:
                return new(ExecutionOutcome.AlreadyDecided, begin.Proposal,
                    $"Proposal {proposal.Code} is already {Status(begin.Proposal ?? proposal)}; nothing was done.");
        }
        metrics.ProposalApproved();
        logger.WorkflowProposalApproved(proposal.Id, LogNames.Approver(approver));
        var approved = begin.Proposal!;
        var (ok, detail) = await ApplyAsync(approved, approver, cancellationToken).ConfigureAwait(false);
        var finish = await store.TransitionAsync(tenant, approved.Id, ProposalStatus.Executing,
            ok ? ProposalStatus.Executed : ProposalStatus.Failed, approver, detail, null, CancellationToken.None).ConfigureAwait(false);
        if (ok) {
            metrics.ProposalExecuted();
            logger.WorkflowProposalExecuted(approved.Id, approved.TicketId);
        } else {
            metrics.ExecutionFailed();
            logger.WorkflowProposalFailed(approved.Id, approved.TicketId, LogNames.Clean(detail.Split(':')[0]));
        }
        if (notifier is not null) {
            await notifier.NotifyUpdatedAsync([HaloPsaMcpResources.WorkflowProposalsUri, HaloPsaMcpResources.TicketUri(approved.TicketId)],
                CancellationToken.None).ConfigureAwait(false);
        }
        return new(ok ? ExecutionOutcome.Executed : ExecutionOutcome.Failed, finish.Proposal ?? approved, detail);
    }

    public async Task<ExecutionResult> RejectAsync(string idOrCode, string by, string? reason, CancellationToken cancellationToken) {
        var tenant = halo.Tenant;
        if (await store.GetAsync(tenant, idOrCode, cancellationToken).ConfigureAwait(false) is not { } proposal) {
            return new(ExecutionOutcome.NotFound, null, $"No workflow proposal {idOrCode}.");
        }
        var result = await store.TransitionAsync(tenant, proposal.Id, ProposalStatus.Pending, ProposalStatus.Rejected, by,
            string.IsNullOrWhiteSpace(reason) ? "rejected" : "rejected: " + reason.Trim(), null, cancellationToken).ConfigureAwait(false);
        switch (result.Outcome) {
            case TransitionOutcome.Done:
                metrics.ProposalRejected();
                logger.WorkflowProposalRejected(proposal.Id, LogNames.Approver(by));
                if (notifier is not null) {
                    await notifier.NotifyUpdatedAsync([HaloPsaMcpResources.WorkflowProposalsUri, HaloPsaMcpResources.TicketUri(proposal.TicketId)],
                        CancellationToken.None).ConfigureAwait(false);
                }
                return new(ExecutionOutcome.Executed, result.Proposal, $"Proposal {proposal.Code} rejected; nothing was changed.");
            case TransitionOutcome.Expired:
                metrics.ProposalExpired();
                return new(ExecutionOutcome.Expired, result.Proposal, $"Proposal {proposal.Code} had already expired.");
            default:
                return new(ExecutionOutcome.AlreadyDecided, result.Proposal ?? proposal,
                    $"Proposal {proposal.Code} is already {Status(result.Proposal ?? proposal)}; nothing was done.");
        }
    }

    private async Task<(bool Ok, string Detail)> ApplyAsync(WorkflowProposal proposal, string approver, CancellationToken cancellationToken) {
        if (policy.CheckExecution(proposal) is { } denied) {
            return (false, "policy: " + denied);
        }
        var fieldsApplied = false;
        try {
            if (await halo.TicketAsync(proposal.TicketId, cancellationToken).ConfigureAwait(false) is null) {
                return (false, $"ticket: ticket {proposal.TicketId} no longer exists");
            }
            var notApplied = new List<string>();
            var c = proposal.Changes;
            if (c.ChangesTicketFields) {
                var update = await halo.RunAsync(client => UpdateTicketCommandHandler.ApplyAsync(client, new UpdateTicketCommand(new UpdateTicketRequest(
                    Id: proposal.TicketId, AgentId: c.AgentId, PriorityId: c.PriorityId, TicketTypeId: c.TicketTypeId, Team: c.Team,
                    Category1: c.Category1, Category2: c.Category2, Category3: c.Category3, Category4: c.Category4)), cancellationToken),
                    cancellationToken).ConfigureAwait(false);
                fieldsApplied = true;
                notApplied.AddRange(update.NotApplied.Select(m => m.Field));
            }
            var action = await halo.RunAsync(client => AddActionCommandHandler.ApplyAsync(client, new AddActionCommand(
                TicketId: proposal.TicketId,
                OutcomeId: c.OutcomeId ?? options.NoteOutcomeId,
                Note: WorkflowNotes.Applied(proposal, approver),
                NewStatusId: c.NewStatusId,
                HiddenFromUser: true,
                SendEmail: false), cancellationToken), cancellationToken).ConfigureAwait(false);
            if (!action.StatusApplied) {
                notApplied.Add("status");
            }
            return (true, notApplied.Count == 0
                ? "applied"
                : "applied; HaloPSA kept other values for " + string.Join(", ", notApplied.Distinct(StringComparer.Ordinal)));
        } catch (HttpRequestException ex) {
            var status = ex.StatusCode is { } s ? ((int)s).ToString(CultureInfo.InvariantCulture) : "no response";
            return (false, $"halopsa: HaloPSA returned {status}" + (fieldsApplied ? " after the ticket fields were updated; the note wasn't added" : ""));
        } catch (Exception ex) when (ex is ToolInputException or InvalidOperationException or JsonException) {
            return (false, "input: HaloPSA couldn't apply the proposal as written" + (fieldsApplied ? " (the ticket fields were updated)" : ""));
        }
    }

    internal static string Status(WorkflowProposal proposal) => proposal.Status.ToString().ToLowerInvariant();
}

internal sealed record ApprovalReply(int ActionId, int AgentId, bool Approve, string Code, string? Reason) {
    /// <summary>Why an approval note doesn't count as a person's, when it doesn't.</summary>
    public string? Ignored { get; init; }

    public DateTimeOffset? Created { get; init; }
}

internal sealed partial class WorkflowApprovals(
    IWorkflowStore store, WorkflowHalo halo, WorkflowExecutor executor, WorkflowOptions options, ILogger<WorkflowApprovals> logger) {
    public async Task<int> HandleTicketAsync(int ticketId, CancellationToken cancellationToken) {
        var pending = await store.ListAsync(halo.Tenant, new ProposalQuery(ticketId, new HashSet<ProposalStatus> { ProposalStatus.Pending }, 50),
            cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0) {
            return 0;
        }
        if (await halo.ServiceAgentIdAsync(cancellationToken).ConfigureAwait(false) is not { } serviceAgent) {
            logger.WorkflowApprovalsSkipped(ticketId);
            return 0;
        }
        var actions = await WorkflowNotes.ActionsAsync(halo, ticketId, cancellationToken).ConfigureAwait(false);
        var all = actions
            .Select(a => Reply(a, serviceAgent))
            .OfType<ApprovalReply>()
            .OrderBy(r => r.ActionId)
            .ToList();
        all = [.. all.Select(r => r.Ignored is null && pending.Any(p => p.Code == r.Code && WrittenBefore(r, p))
            ? r with { Ignored = "written before the proposal" }
            : r)];
        foreach (var ignored in all.Where(r => r.Ignored is not null && pending.Any(p => p.Code == r.Code))) {
            logger.WorkflowApprovalNoteIgnored(ignored.Code, ignored.ActionId, LogValue.Clean(ignored.Ignored));
        }
        var replies = all.Where(r => r.Ignored is null).ToList();
        var answered = pending
            .Select(p => (Proposal: p, Reply: replies.FirstOrDefault(r => r.Code == p.Code && p.NoteActionId is { } note && r.ActionId > note)))
            .Where(x => x.Reply is not null)
            .ToList();
        var handled = 0;
        foreach (var (proposal, reply) in answered) {
            var approver = "agent:" + reply!.AgentId.ToString(CultureInfo.InvariantCulture);
            var result = reply.Approve
                ? await executor.ApproveAsync(proposal.Id, approver, null, cancellationToken).ConfigureAwait(false)
                : await executor.RejectAsync(proposal.Id, approver, reply.Reason, cancellationToken).ConfigureAwait(false);
            handled += result.Outcome is ExecutionOutcome.Executed or ExecutionOutcome.Failed ? 1 : 0;
        }
        return handled;
    }

    internal ApprovalReply? Reply(JsonElement action, int serviceAgent) {
        var agent = HaloPsaJson.Int(action, "who_agentid");
        var id = HaloPsaJson.Int(action, "id");
        var byAnotherAgent = agent is > 0 && agent != serviceAgent;
        var privateNote = id is > 0 && HaloPsaJson.Bool(action, "hiddenfromuser") == true;
        if (!byAnotherAgent || !privateNote || !Approves(agent!.Value)) {
            return null;
        }
        var reply = WorkflowNotes.Text(action).Split('\n')
            .Select(line => CommandPattern().Match(line.Trim()))
            .Where(m => m.Success)
            .Select(m => new ApprovalReply(id!.Value, agent!.Value,
                m.Groups["verb"].Value.Equals("approve", StringComparison.OrdinalIgnoreCase),
                m.Groups["code"].Value.ToUpperInvariant(),
                m.Groups["reason"].Success && m.Groups["reason"].Value.Trim().Length > 0 ? m.Groups["reason"].Value.Trim() : null))
            .FirstOrDefault();
        if (reply is not { Approve: true }) {
            return reply;
        }
        if (HaloPsaJson.String(action, "actionby_application_id") is { Length: > 0 } application && !options.ApprovalApplications.Contains(application)) {
            return reply with { Ignored = "written through the API application " + application };
        }
        var created = HaloTime(action, "actiondatecreated") ?? HaloTime(action, "datetime");
        var updated = HaloTime(action, "last_updated");
        if (updated is { } u && (created is not { } c || u - c > EditTolerance)) {
            return reply with { Ignored = "edited after it was written" };
        }
        return reply with { Created = created };
    }

    private static readonly TimeSpan EditTolerance = TimeSpan.FromMinutes(1);

    // HaloPSA's clock can differ from this server's.
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    private static bool WrittenBefore(ApprovalReply reply, WorkflowProposal proposal) =>
        reply.Created is { } created && created < proposal.CreatedAt - ClockSkew;

    private static DateTimeOffset? HaloTime(JsonElement action, string name) =>
        HaloPsaJson.String(action, name) is { Length: > 0 } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value)
            ? value
            : null;

    private bool Approves(int agent) => options.Approvers.Count == 0 || options.Approvers.Contains(agent);

    [GeneratedRegex("^(?:(?<verb>approve)\\s+(?<code>WF-[A-HJ-NP-Z2-9]{6})\\.?|(?<verb>reject)\\s+(?<code>WF-[A-HJ-NP-Z2-9]{6})(?:\\s+(?<reason>.{1,300}))?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CommandPattern();

    /// <summary>True when the note text holds a line the approvals handler would act on.</summary>
    internal static bool HasCommand(string? noteText) =>
        noteText is { Length: > 0 } && WorkflowNotes.Text(noteText).Split('\n').Any(line => CommandPattern().IsMatch(line.Trim()));
}
