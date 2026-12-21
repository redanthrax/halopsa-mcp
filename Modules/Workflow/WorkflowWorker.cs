using Anthropic.Exceptions;
using HaloPsaMcp.Modules.HaloPsa.Events;

namespace HaloPsaMcp.Modules.Workflow;

internal sealed class WorkflowEventProcessor(
    IEventInbox inbox, IWorkflowStore store, WorkflowHalo halo, WorkflowAgent? agent, WorkflowProposer proposer, WorkflowApprovals approvals,
    WorkflowOptions options, WorkflowMetrics metrics, TimeProvider clock, ILogger<WorkflowEventProcessor> logger) {
    internal const string Claimer = "workflow-worker";

    public async Task<string?> ProcessAsync(EventEntry entry, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(entry);
        var tenant = halo.Tenant;
        var claim = await inbox.ClaimAsync(tenant, entry.Id, Claimer, cancellationToken).ConfigureAwait(false);
        if (claim.Outcome != EventChangeOutcome.Done) {
            return null;
        }
        string note;
        try {
            note = await HandleAsync(entry, cancellationToken).ConfigureAwait(false);
        } catch (Exception ex) when (ex is HttpRequestException or AnthropicException or WorkflowModelException or InvalidOperationException or System.Text.Json.JsonException) {
            metrics.RunFailed();
            logger.WorkflowEventFailed(entry.Id, ex.GetType().Name);
            note = "failed: " + ex.GetType().Name;
        }
        note = note.Length <= EventInboxOptions.NoteMaxLength ? note : note[..EventInboxOptions.NoteMaxLength];
        await inbox.CompleteAsync(tenant, entry.Id, Claimer, note, CancellationToken.None).ConfigureAwait(false);
        logger.WorkflowEventCompleted(entry.Id, note.Split(':')[0]);
        return note;
    }

    private async Task<string> HandleAsync(EventEntry entry, CancellationToken cancellationToken) {
        if (entry.RecordType != "ticket" || entry.RecordId is not { } ticketId) {
            return "no match: not a ticket event";
        }
        var serviceAgent = await halo.ServiceAgentIdAsync(cancellationToken).ConfigureAwait(false);
        if (serviceAgent is not null && entry.AgentId == serviceAgent) {
            return "skipped: the workflow's own change";
        }
        var handled = await approvals.HandleTicketAsync(ticketId, cancellationToken).ConfigureAwait(false);
        if (!options.Enabled || agent is null) {
            return handled > 0 ? $"approvals: {handled} handled" : "no match";
        }
        var candidates = options.Rules.Where(r => r.Enabled && entry.EventNumber is { } n && r.Events.Contains(n)).ToList();
        if (candidates.Count == 0) {
            return handled > 0 ? $"approvals: {handled} handled" : "no match";
        }
        if (await halo.TicketAsync(ticketId, cancellationToken).ConfigureAwait(false) is not { } ticket) {
            return "no match: ticket not found";
        }
        if (candidates.FirstOrDefault(r => r.Conditions.Matches(ticket)) is not { } rule) {
            return handled > 0 ? $"approvals: {handled} handled" : "no match";
        }
        var open = await store.ListAsync(halo.Tenant, new ProposalQuery(ticketId, new HashSet<ProposalStatus> { ProposalStatus.Pending }, 50),
            cancellationToken).ConfigureAwait(false);
        if (open.FirstOrDefault(p => p.Rule == rule.Name) is { } waiting) {
            await proposer.EnsureNoteAsync(waiting, cancellationToken).ConfigureAwait(false);
            return $"skipped: proposal {waiting.Code} is pending";
        }
        if (!await store.TryStartRunAsync(halo.Tenant, entry.Id, cancellationToken).ConfigureAwait(false)) {
            return "skipped: already processed";
        }
        if (!await store.TryConsumeDailyRunAsync(halo.Tenant, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), options.MaxRunsPerDay,
                cancellationToken).ConfigureAwait(false)) {
            metrics.RunCapped();
            logger.WorkflowDailyCapReached(entry.Id, options.MaxRunsPerDay);
            return "skipped: daily run cap reached";
        }

        var context = new WorkflowRunContext(entry.Id, entry.Event, entry.EventNumber, ticketId, ticket, rule);
        metrics.RunStarted();
        logger.WorkflowRunStarted(entry.Id, rule.Name, rule.Model ?? options.Model);
        var run = await agent.RunAsync(context, cancellationToken).ConfigureAwait(false);
        metrics.RunCompleted(run);
        logger.WorkflowRunFinished(entry.Id, rule.Name, Outcome(run.Outcome), run.InputTokens, run.OutputTokens, run.ModelCalls, run.ToolCalls);
        if (run.Outcome != WorkflowRunOutcome.Proposed) {
            return Outcome(run.Outcome) + ": rule " + rule.Name;
        }
        var created = await proposer.CreateAsync(context, run, cancellationToken).ConfigureAwait(false);
        return created.Proposal is { } proposal
            ? $"proposal {proposal.Code} ({proposal.Id})"
            : "refused: " + created.Refusal;
    }

    internal static string Outcome(WorkflowRunOutcome outcome) => outcome switch {
        WorkflowRunOutcome.Proposed => "proposed",
        WorkflowRunOutcome.NoProposal => "no proposal",
        WorkflowRunOutcome.Refused => "model refused",
        WorkflowRunOutcome.BudgetExceeded => "token budget exceeded",
        WorkflowRunOutcome.TimedOut => "timed out",
        WorkflowRunOutcome.Truncated => "output truncated",
        _ => "turn limit reached"
    };
}

internal sealed class WorkflowWorker(
    IEventInbox inbox, IWorkflowStore store, WorkflowHalo halo, WorkflowEventProcessor processor, WorkflowOptions options,
    WorkflowMetrics metrics, TimeProvider clock, ILogger<WorkflowWorker> logger) : BackgroundService {
    internal static readonly TimeSpan ExpirySweepInterval = TimeSpan.FromMinutes(1);
    private DateTimeOffset _lastExpirySweep = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        logger.WorkflowWorkerStarted(options.Rules.Count(r => r.Enabled), options.Provider, options.Model, options.Concurrency, options.MaxRunsPerDay);
        while (!stoppingToken.IsCancellationRequested) {
            try {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                // The worker is a boundary: one bad poll must not stop it, and the next poll retries.
                logger.WorkflowPollFailed(ex.GetType().Name);
            }
            try {
                await Task.Delay(options.PollInterval, clock, stoppingToken).ConfigureAwait(false);
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                return;
            }
        }
    }

    internal async Task<int> PollOnceAsync(CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        if (now - _lastExpirySweep >= ExpirySweepInterval) {
            await ExpireAsync(cancellationToken).ConfigureAwait(false);
            _lastExpirySweep = now;
        }
        var page = await inbox.ListAsync(halo.Tenant,
            new EventQuery(null, "ticket", new HashSet<EventStatus> { EventStatus.New }, 50), cancellationToken).ConfigureAwait(false);
        using var gate = new SemaphoreSlim(options.Concurrency);
        var results = await Task.WhenAll(page.Entries.Select(async entry => {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try {
                return await processor.ProcessAsync(entry, cancellationToken).ConfigureAwait(false);
            } finally {
                gate.Release();
            }
        })).ConfigureAwait(false);
        return results.Count(r => r is not null);
    }

    private async Task ExpireAsync(CancellationToken cancellationToken) {
        var expired = await store.ListAsync(halo.Tenant, new ProposalQuery(null, new HashSet<ProposalStatus> { ProposalStatus.Expired }, 200),
            cancellationToken).ConfigureAwait(false);
        foreach (var proposal in expired) {
            var result = await store.TransitionAsync(halo.Tenant, proposal.Id, ProposalStatus.Pending, ProposalStatus.Expired, "expiry", null, null,
                cancellationToken).ConfigureAwait(false);
            if (result.Outcome == TransitionOutcome.Done) {
                metrics.ProposalExpired();
                logger.WorkflowProposalExpired(proposal.Id, proposal.TicketId);
            }
        }
    }
}

internal sealed class WorkflowMetrics {
    private long _runsStarted;
    private long _runsCompleted;
    private long _runsFailed;
    private long _runsCapped;
    private long _tokensIn;
    private long _tokensOut;
    private long _created;
    private long _approved;
    private long _rejected;
    private long _expired;
    private long _executed;
    private long _executionFailed;

    public long RunsStarted => Interlocked.Read(ref _runsStarted);
    public long RunsCompleted => Interlocked.Read(ref _runsCompleted);
    public long RunsFailed => Interlocked.Read(ref _runsFailed);
    public long RunsCapped => Interlocked.Read(ref _runsCapped);
    public long TokensIn => Interlocked.Read(ref _tokensIn);
    public long TokensOut => Interlocked.Read(ref _tokensOut);
    public long ProposalsCreated => Interlocked.Read(ref _created);
    public long ProposalsApproved => Interlocked.Read(ref _approved);
    public long ProposalsRejected => Interlocked.Read(ref _rejected);
    public long ProposalsExpired => Interlocked.Read(ref _expired);
    public long ProposalsExecuted => Interlocked.Read(ref _executed);
    public long ProposalsFailed => Interlocked.Read(ref _executionFailed);

    internal void RunStarted() => Interlocked.Increment(ref _runsStarted);

    internal void RunCompleted(WorkflowRunResult run) {
        Interlocked.Increment(ref _runsCompleted);
        Interlocked.Add(ref _tokensIn, run.InputTokens);
        Interlocked.Add(ref _tokensOut, run.OutputTokens);
    }

    internal void RunFailed() => Interlocked.Increment(ref _runsFailed);
    internal void RunCapped() => Interlocked.Increment(ref _runsCapped);
    internal void ProposalCreated() => Interlocked.Increment(ref _created);
    internal void ProposalApproved() => Interlocked.Increment(ref _approved);
    internal void ProposalRejected() => Interlocked.Increment(ref _rejected);
    internal void ProposalExpired() => Interlocked.Increment(ref _expired);
    internal void ProposalExecuted() => Interlocked.Increment(ref _executed);
    internal void ExecutionFailed() => Interlocked.Increment(ref _executionFailed);

    internal IEnumerable<(string Name, long Value)> Counters() => [
        ("halopsa_mcp_workflow_runs_started_total", RunsStarted),
        ("halopsa_mcp_workflow_runs_completed_total", RunsCompleted),
        ("halopsa_mcp_workflow_runs_failed_total", RunsFailed),
        ("halopsa_mcp_workflow_runs_capped_total", RunsCapped),
        ("halopsa_mcp_workflow_input_tokens_total", TokensIn),
        ("halopsa_mcp_workflow_output_tokens_total", TokensOut),
        ("halopsa_mcp_workflow_proposals_created_total", ProposalsCreated),
        ("halopsa_mcp_workflow_proposals_approved_total", ProposalsApproved),
        ("halopsa_mcp_workflow_proposals_rejected_total", ProposalsRejected),
        ("halopsa_mcp_workflow_proposals_expired_total", ProposalsExpired),
        ("halopsa_mcp_workflow_proposals_executed_total", ProposalsExecuted),
        ("halopsa_mcp_workflow_proposals_failed_total", ProposalsFailed)
    ];
}

/// <summary>Workflow logs carry ids, counts and outcome names only: never ticket content, prompts, model output or notes.</summary>
internal static partial class WorkflowLog {
    [LoggerMessage(EventId = 1700, Level = LogLevel.Information,
        Message = "Workflow worker started | rules={Rules} provider={Provider} model={Model} concurrency={Concurrency} maxRunsPerDay={MaxRunsPerDay}")]
    public static partial void WorkflowWorkerStarted(this ILogger logger, int rules, string provider, string model, int concurrency, int maxRunsPerDay);

    [LoggerMessage(EventId = 1701, Level = LogLevel.Warning, Message = "Workflow poll failed | error={Error}")]
    public static partial void WorkflowPollFailed(this ILogger logger, string error);

    [LoggerMessage(EventId = 1702, Level = LogLevel.Information, Message = "Workflow run started | event={InboxEventId} rule={Rule} model={Model}")]
    public static partial void WorkflowRunStarted(this ILogger logger, string inboxEventId, string rule, string model);

    [LoggerMessage(EventId = 1703, Level = LogLevel.Information,
        Message = "Workflow run finished | event={InboxEventId} rule={Rule} outcome={Outcome} inputTokens={InputTokens} outputTokens={OutputTokens} modelCalls={ModelCalls} toolCalls={ToolCalls}")]
    public static partial void WorkflowRunFinished(
        this ILogger logger, string inboxEventId, string rule, string outcome, long inputTokens, long outputTokens, int modelCalls, int toolCalls);

    [LoggerMessage(EventId = 1704, Level = LogLevel.Warning, Message = "Workflow event failed | event={InboxEventId} error={Error}")]
    public static partial void WorkflowEventFailed(this ILogger logger, string inboxEventId, string error);

    [LoggerMessage(EventId = 1705, Level = LogLevel.Information, Message = "Workflow event completed | event={InboxEventId} result={Result}")]
    public static partial void WorkflowEventCompleted(this ILogger logger, string inboxEventId, string result);

    [LoggerMessage(EventId = 1706, Level = LogLevel.Warning, Message = "Workflow daily run cap reached | event={InboxEventId} cap={Cap}")]
    public static partial void WorkflowDailyCapReached(this ILogger logger, string inboxEventId, int cap);

    [LoggerMessage(EventId = 1707, Level = LogLevel.Information, Message = "Workflow proposal created | id={Id} code={Code} ticket={TicketId} rule={Rule}")]
    public static partial void WorkflowProposalCreated(this ILogger logger, string id, string code, int ticketId, string rule);

    [LoggerMessage(EventId = 1708, Level = LogLevel.Information, Message = "Workflow proposal approved | id={Id} approver={Approver}")]
    public static partial void WorkflowProposalApproved(this ILogger logger, string id, string approver);

    [LoggerMessage(EventId = 1709, Level = LogLevel.Information, Message = "Workflow proposal rejected | id={Id} by={By}")]
    public static partial void WorkflowProposalRejected(this ILogger logger, string id, string by);

    [LoggerMessage(EventId = 1710, Level = LogLevel.Information, Message = "Workflow proposal executed | id={Id} ticket={TicketId}")]
    public static partial void WorkflowProposalExecuted(this ILogger logger, string id, int ticketId);

    [LoggerMessage(EventId = 1711, Level = LogLevel.Warning, Message = "Workflow proposal failed | id={Id} ticket={TicketId} reason={Reason}")]
    public static partial void WorkflowProposalFailed(this ILogger logger, string id, int ticketId, string reason);

    [LoggerMessage(EventId = 1712, Level = LogLevel.Information, Message = "Workflow proposal expired | id={Id} ticket={TicketId}")]
    public static partial void WorkflowProposalExpired(this ILogger logger, string id, int ticketId);

    [LoggerMessage(EventId = 1713, Level = LogLevel.Warning, Message = "Workflow tool call refused | event={InboxEventId} tool={Tool} reason={Reason}")]
    public static partial void WorkflowToolRefused(this ILogger logger, string inboxEventId, string tool, string reason);

    [LoggerMessage(EventId = 1714, Level = LogLevel.Warning,
        Message = "Workflow note approvals skipped: the service agent's id is unknown (set HALOPSA_WORKFLOW_AGENT_ID) | ticket={TicketId}")]
    public static partial void WorkflowApprovalsSkipped(this ILogger logger, int ticketId);

    [LoggerMessage(EventId = 1715, Level = LogLevel.Warning, Message = "Workflow client-credentials token request failed | status={Status}")]
    public static partial void WorkflowTokenFailed(this ILogger logger, int status);

    [LoggerMessage(EventId = 1716, Level = LogLevel.Warning, Message = "Workflow service agent lookup (/Agent/me) failed | status={Status}")]
    public static partial void WorkflowAgentLookupFailed(this ILogger logger, int status);

    [LoggerMessage(EventId = 1717, Level = LogLevel.Warning,
        Message = "Workflow approval note ignored: it was written through an API application, not by a person in HaloPSA | code={Code} action={ActionId} application={Application}")]
    public static partial void WorkflowApprovalNoteIgnored(this ILogger logger, string code, int actionId, string application);
}
