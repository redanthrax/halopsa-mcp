using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Events;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Workflow;
using HaloPsaMcp.Tests.TestDoubles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

public sealed class WorkflowEventTests {
    [Fact]
    public async Task Events_no_rule_listens_to_are_completed_without_reading_the_ticket_or_calling_the_model() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AddTicket(42);
        var entry = await kit.EventAsync(42, eventNumber: 76);

        var note = await kit.Processor.ProcessAsync(entry, CancellationToken.None);

        Assert.Equal("no match", note);
        Assert.Empty(kit.Model.Requests);
        Assert.DoesNotContain(kit.Halo.Requests, r => r.Path == "/api/Tickets/42");
        var completed = await kit.EntryAsync(entry.Id);
        Assert.Equal(EventStatus.Completed, completed.Status);
        Assert.Equal(WorkflowEventProcessor.Claimer, completed.CompletedBy);
        Assert.Equal("no match", completed.Note);
    }

    [Fact]
    public async Task Conditions_are_evaluated_against_a_fresh_read_of_the_ticket() {
        var rule = WorkflowKit.Rule(conditions: new WorkflowConditions {
            TicketTypeIds = new HashSet<int> { 5 }, Teams = new HashSet<string> { "Service Desk" }
        });
        using var kit = WorkflowKit.Create(WorkflowKit.DefaultOptions(rule));
        kit.Halo.AddTicket(42, ticketTypeId: 1);
        kit.Halo.AddTicket(43, ticketTypeId: 5);
        kit.Model.EndTurn();

        var skipped = await kit.Processor.ProcessAsync(await kit.EventAsync(42), CancellationToken.None);
        var matched = await kit.Processor.ProcessAsync(await kit.EventAsync(43), CancellationToken.None);

        Assert.Equal("no match", skipped);
        Assert.Equal("no proposal: rule triage", matched);
        Assert.Single(kit.Model.Requests);
        Assert.Contains(kit.Halo.Requests, r => r.Path == "/api/Tickets/42");
    }

    [Fact]
    public async Task A_matching_event_creates_a_proposal_and_a_private_non_emailing_note_that_keeps_the_status() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AddTicket(42, statusId: 2);
        kit.Model.Propose(WorkflowKit.Proposal(reply: "Hi, we're replacing the toner <img src=x onerror=alert(1)>."));
        var entry = await kit.EventAsync(42);

        var note = await kit.Processor.ProcessAsync(entry, CancellationToken.None);

        var proposal = Assert.Single(await kit.Store.ListAsync(WorkflowKit.Tenant, new ProposalQuery(42, null, 10), CancellationToken.None));
        Assert.Equal($"proposal {proposal.Code} ({proposal.Id})", note);
        Assert.Equal(ProposalStatus.Pending, proposal.Status);
        var post = JsonNode.Parse(Assert.Single(kit.Halo.Posts("/api/Actions")).Body!)!.AsArray()[0]!;
        Assert.False(post["sendemail"]!.GetValue<bool>());
        Assert.True(post["hiddenfromuser"]!.GetValue<bool>());
        Assert.Equal(2, post["new_status"]!.GetValue<int>());
        Assert.Equal(7, post["outcome_id"]!.GetValue<int>());
        Assert.Null(post["emailto"]);
        var html = post["note_html"]!.GetValue<string>();
        Assert.Contains(proposal.Code, html, StringComparison.Ordinal);
        Assert.Contains("has not been sent", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
        Assert.Contains("&lt;img", html, StringComparison.Ordinal);
        Assert.Empty(kit.Halo.Posts("/api/Tickets"));
        Assert.Equal(2, kit.Halo.Tickets[42]["status_id"]!.GetValue<int>());
        Assert.NotNull(proposal.NoteActionId);
        Assert.Equal(1, kit.Metrics.ProposalsCreated);
        Assert.Equal(1, kit.Metrics.RunsStarted);
    }

    [Fact]
    public async Task The_same_event_never_runs_twice_and_a_retried_proposal_posts_no_second_note() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AddTicket(42);
        kit.Model.Propose(WorkflowKit.Proposal());
        var entry = await kit.EventAsync(42, deliveryId: "d-1");

        await kit.Processor.ProcessAsync(entry, CancellationToken.None);
        var duplicate = await kit.EventAsync(42, deliveryId: "d-1");
        var again = await kit.Processor.ProcessAsync(entry, CancellationToken.None);

        Assert.Equal(entry.Id, duplicate.Id);
        Assert.Null(again);
        Assert.Single(kit.Model.Requests);
        Assert.Single(kit.Halo.Posts("/api/Actions"));
        Assert.False(await kit.Store.TryStartRunAsync(WorkflowKit.Tenant, entry.Id, CancellationToken.None));
    }

    [Fact]
    public async Task A_proposal_whose_note_is_already_on_the_ticket_is_not_posted_again() {
        using var kit = WorkflowKit.Create();
        var ticket = kit.Halo.AddTicket(42);
        var context = new WorkflowRunContext("ev_x", null, 3, 42, JsonSerializer.SerializeToElement(ticket), WorkflowKit.Rule());
        var run = new WorkflowRunResult(WorkflowRunOutcome.Proposed,
            new ProposalDraft("r", new ProposedChanges { PriorityId = 2 }, null, null), "m", 1, 1, 1, 1);

        var first = await kit.Proposer.CreateAsync(context, run, CancellationToken.None);
        var stored = await kit.Store.GetAsync(WorkflowKit.Tenant, first.Proposal!.Id, CancellationToken.None);
        Assert.NotNull(stored!.NoteActionId);
        var second = await kit.Proposer.CreateAsync(context, run, CancellationToken.None);

        Assert.Equal(first.Proposal.Id, second.Proposal!.Id);
        Assert.Single(kit.Halo.Posts("/api/Actions"));
    }

    [Fact]
    public async Task A_proposal_note_that_failed_to_post_is_posted_on_the_next_event() {
        using var kit = WorkflowKit.Create(WorkflowKit.DefaultOptions(WorkflowKit.Rule(events: [3, 1032])));
        kit.Halo.AddTicket(42);
        kit.Model.Propose(WorkflowKit.Proposal());
        kit.Halo.FailPathPrefix = "/api/Actions";
        kit.Halo.FailPath = System.Net.HttpStatusCode.InternalServerError;

        var first = await kit.Processor.ProcessAsync(await kit.EventAsync(42), CancellationToken.None);
        kit.Halo.FailPathPrefix = null;
        var second = await kit.Processor.ProcessAsync(await kit.EventAsync(42, eventNumber: 1032, agentId: 12), CancellationToken.None);

        Assert.Equal("failed: HaloPsaApiException", first);
        Assert.StartsWith("skipped: proposal WF-", second, StringComparison.Ordinal);
        var proposal = Assert.Single(await kit.Store.ListAsync(WorkflowKit.Tenant, new ProposalQuery(42, null, 10), CancellationToken.None));
        Assert.NotNull(proposal.NoteActionId);
        Assert.Single(kit.Model.Requests);
    }

    [Fact]
    public async Task Events_caused_by_the_service_agent_are_skipped() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AddTicket(42);

        var note = await kit.Processor.ProcessAsync(await kit.EventAsync(42, eventNumber: 1032, agentId: FakeHalo.ServiceAgentId), CancellationToken.None);

        Assert.Equal("skipped: the workflow's own change", note);
        Assert.Empty(kit.Model.Requests);
    }

    [Fact]
    public async Task A_pending_proposal_for_the_same_rule_stops_another_run_on_that_ticket() {
        using var kit = WorkflowKit.Create(WorkflowKit.DefaultOptions(WorkflowKit.Rule(events: [3, 1032])));
        var proposal = await kit.ProposeAsync(42);

        var note = await kit.Processor.ProcessAsync(await kit.EventAsync(42, eventNumber: 1032, agentId: 12), CancellationToken.None);

        Assert.Equal($"skipped: proposal {proposal.Code} is pending", note);
        Assert.Single(kit.Model.Requests);
    }

    [Fact]
    public async Task The_daily_run_cap_is_enforced() {
        using var kit = WorkflowKit.Create(WorkflowKit.DefaultOptions(WorkflowKit.Rule()) with { MaxRunsPerDay = 1 });
        kit.Halo.AddTicket(42);
        kit.Halo.AddTicket(43);
        kit.Model.EndTurn();

        await kit.Processor.ProcessAsync(await kit.EventAsync(42), CancellationToken.None);
        var capped = await kit.Processor.ProcessAsync(await kit.EventAsync(43), CancellationToken.None);

        Assert.Equal("skipped: daily run cap reached", capped);
        Assert.Single(kit.Model.Requests);
        Assert.Equal(1, kit.Metrics.RunsCapped);
    }

    [Fact]
    public async Task An_event_claimed_by_someone_else_is_left_alone() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AddTicket(42);
        var entry = await kit.EventAsync(42);
        await kit.Inbox.ClaimAsync(WorkflowKit.Tenant, entry.Id, "session:someone", CancellationToken.None);

        Assert.Null(await kit.Processor.ProcessAsync(entry, CancellationToken.None));
        Assert.Empty(kit.Model.Requests);
    }

    [Fact]
    public async Task The_worker_polls_new_ticket_events_and_completes_each_once() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AddTicket(42);
        kit.Halo.AddTicket(43);
        kit.Model.EndTurn().EndTurn();
        await kit.EventAsync(42);
        await kit.EventAsync(43);

        var processed = await kit.Worker.PollOnceAsync(CancellationToken.None);
        var again = await kit.Worker.PollOnceAsync(CancellationToken.None);

        Assert.Equal(2, processed);
        Assert.Equal(0, again);
        Assert.Equal(2, kit.Model.Requests.Count);
    }

    [Fact]
    public async Task Model_errors_complete_the_event_with_a_note() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AddTicket(42);
        kit.Model.Then((_, _) => throw new HttpRequestException("network"));

        var note = await kit.Processor.ProcessAsync(await kit.EventAsync(42), CancellationToken.None);

        Assert.Equal("failed: HttpRequestException", note);
        Assert.Equal(1, kit.Metrics.RunsFailed);
    }

    [Fact]
    public async Task Logs_and_metrics_carry_no_ticket_content_prompts_or_model_output() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AddTicket(42, summary: "SECRET-SUMMARY-TEXT");
        kit.Model.Propose(WorkflowKit.Proposal(note: "SECRET-NOTE-TEXT", reply: "SECRET-REPLY-TEXT"));
        var proposal = Assert.IsType<string>(await kit.Processor.ProcessAsync(await kit.EventAsync(42), CancellationToken.None));
        var code = proposal.Split(' ')[1];
        kit.Halo.AddAction(42, 12, "approve " + code);
        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        var logs = string.Join("\n", kit.Logs.Entries.Select(e => e.Message));
        var metrics = new System.Text.StringBuilder();
        HaloPsaMcp.Modules.Common.Metrics.MetricsEndpoint.AppendWorkflowCounters(metrics, kit.Metrics);

        Assert.Contains("Workflow run finished", logs, StringComparison.Ordinal);
        Assert.Contains("halopsa_mcp_workflow_proposals_executed_total 1", metrics.ToString(), StringComparison.Ordinal);
        foreach (var secret in new[] { "SECRET-SUMMARY-TEXT", "SECRET-NOTE-TEXT", "SECRET-REPLY-TEXT", "Printer problems", "Suggest a category" }) {
            Assert.DoesNotContain(secret, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, metrics.ToString(), StringComparison.Ordinal);
        }
    }
}

public sealed class WorkflowApprovalTests {
    [Fact]
    public async Task An_agents_private_approve_note_executes_the_proposal_once_without_email() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42, new Dictionary<string, object> {
            ["category_1"] = "Hardware", ["priority_id"] = 3, ["outcome_id"] = 9, ["new_status_id"] = 5
        }, reply: "DRAFT-REPLY");
        kit.Halo.AddAction(42, 12, "<p>approve " + proposal.Code + "</p>");

        var handled = await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);
        var second = await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Equal(0, second);
        var executed = await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None);
        Assert.Equal(ProposalStatus.Executed, executed!.Status);
        Assert.Equal("agent:12", executed.DecidedBy);
        var update = JsonNode.Parse(Assert.Single(kit.Halo.Posts("/api/Tickets")).Body!)!.AsArray()[0]!.AsObject();
        Assert.Equal(3, update["priority_id"]!.GetValue<int>());
        Assert.Equal("Hardware", update["category_1"]!.GetValue<string>());
        Assert.DoesNotContain(update, p => p.Key.Contains("email", StringComparison.OrdinalIgnoreCase));
        var applied = JsonNode.Parse(kit.Halo.Posts("/api/Actions").Last().Body!)!.AsArray()[0]!;
        Assert.False(applied["sendemail"]!.GetValue<bool>());
        Assert.True(applied["hiddenfromuser"]!.GetValue<bool>());
        Assert.Equal(9, applied["outcome_id"]!.GetValue<int>());
        Assert.Equal(5, applied["new_status"]!.GetValue<int>());
        Assert.DoesNotContain("DRAFT-REPLY", applied["note_html"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.All(kit.Halo.Posts("/api/Actions"), p => Assert.DoesNotContain("emailto", p.Body!, StringComparison.Ordinal));
        Assert.Equal(1, kit.Metrics.ProposalsApproved);
        Assert.Equal(1, kit.Metrics.ProposalsExecuted);
    }

    [Theory]
    [InlineData(55, true, "approve {0}", "end user (not an agent)")]
    [InlineData(FakeHalo.ServiceAgentId, true, "approve {0}", "the service agent itself")]
    [InlineData(12, false, "approve {0}", "a visible note")]
    [InlineData(12, true, "Looks fine, approve {0} later", "text around the command")]
    [InlineData(12, true, "approve {0} but change the team", "approve with extra words")]
    public async Task Replies_that_are_not_an_agents_private_approval_are_ignored(int agent, bool hidden, string text, string why) {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        var author = agent == 55 ? 0 : agent;
        kit.Halo.AddAction(42, author, string.Format(System.Globalization.CultureInfo.InvariantCulture, text, proposal.Code), hidden);

        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        var stored = await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None);
        Assert.True(stored!.Status == ProposalStatus.Pending, why);
        Assert.Empty(kit.Halo.Posts("/api/Tickets"));
    }

    [Fact]
    public async Task The_approver_allowlist_limits_who_can_approve_by_note() {
        using var kit = WorkflowKit.Create(WorkflowKit.DefaultOptions(WorkflowKit.Rule()) with { Approvers = new HashSet<int> { 12 } });
        var proposal = await kit.ProposeAsync(42);
        kit.Halo.AddAction(42, 13, "approve " + proposal.Code);
        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);
        Assert.Equal(ProposalStatus.Pending, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);

        kit.Halo.AddAction(42, 12, "approve " + proposal.Code.ToLowerInvariant());
        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        Assert.Equal(ProposalStatus.Executed, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task An_approval_note_written_through_an_api_application_is_ignored_and_a_persons_note_still_applies() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        kit.Halo.AddAction(42, 12, "approve " + proposal.Code, application: "Example MCP Server");

        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        Assert.Equal(ProposalStatus.Pending, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
        Assert.Contains(kit.Logs.Entries, e => e.Level == LogLevel.Warning
            && e.Message.Contains("approval note ignored", StringComparison.Ordinal) && e.Message.Contains(proposal.Code, StringComparison.Ordinal));

        kit.Halo.AddAction(42, 12, "approve " + proposal.Code, application: WorkflowOptions.AgentWebApplication);
        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        Assert.Equal(ProposalStatus.Executed, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
    }

    private static string HaloTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ff", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task An_approval_note_edited_after_it_was_written_is_ignored() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        var note = kit.Halo.AddAction(42, 12, "approve " + proposal.Code, application: WorkflowOptions.AgentWebApplication);
        note["datetime"] = HaloTime(proposal.CreatedAt.AddMinutes(1));
        note["actiondatecreated"] = HaloTime(proposal.CreatedAt.AddMinutes(1));
        note["last_updated"] = HaloTime(proposal.CreatedAt.AddHours(2));

        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        Assert.Equal(ProposalStatus.Pending, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
        Assert.Contains(kit.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("edited", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_approval_note_written_before_the_proposal_is_ignored() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        var note = kit.Halo.AddAction(42, 12, "approve " + proposal.Code, application: WorkflowOptions.AgentWebApplication);
        note["actiondatecreated"] = HaloTime(proposal.CreatedAt.AddHours(-1));

        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        Assert.Equal(ProposalStatus.Pending, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
        Assert.Contains(kit.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("before the proposal", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_approval_note_typed_after_the_proposal_and_never_edited_applies() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        var note = kit.Halo.AddAction(42, 12, "approve " + proposal.Code, application: WorkflowOptions.AgentWebApplication);
        note["datetime"] = HaloTime(proposal.CreatedAt.AddMinutes(3));
        note["actiondatecreated"] = HaloTime(proposal.CreatedAt.AddMinutes(3));
        note["last_updated"] = HaloTime(proposal.CreatedAt.AddMinutes(3).AddSeconds(2));

        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        Assert.Equal(ProposalStatus.Executed, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
    }

    [Theory]
    [InlineData("approve WF-ABC234", true)]
    [InlineData("<p>Checked it.</p><p>reject WF-ABC234 wrong team</p>", true)]
    [InlineData("Will approve WF-ABC234 after lunch", false)]
    [InlineData("Called the user back.", false)]
    public void HasCommand_uses_the_approvals_handlers_own_parsing(string note, bool expected) =>
        Assert.Equal(expected, WorkflowApprovals.HasCommand(note));

    [Fact]
    public async Task Configured_applications_count_as_a_person_and_the_approver_allowlist_still_applies() {
        using var kit = WorkflowKit.Create(WorkflowKit.DefaultOptions(WorkflowKit.Rule()) with {
            Approvers = new HashSet<int> { 12 },
            ApprovalApplications = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Example Mobile App" }
        });
        var proposal = await kit.ProposeAsync(42);
        kit.Halo.AddAction(42, 13, "approve " + proposal.Code, application: "example mobile app");
        kit.Halo.AddAction(42, 12, "approve " + proposal.Code, application: WorkflowOptions.AgentWebApplication);
        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);
        Assert.Equal(ProposalStatus.Pending, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);

        kit.Halo.AddAction(42, 12, "approve " + proposal.Code, application: "Example Mobile App");
        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        Assert.Equal(ProposalStatus.Executed, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task A_reject_note_rejects_without_touching_the_ticket() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        kit.Halo.AddAction(42, 12, "reject " + proposal.Code + " wrong team");

        await kit.Approvals.HandleTicketAsync(42, CancellationToken.None);

        var stored = await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None);
        Assert.Equal(ProposalStatus.Rejected, stored!.Status);
        Assert.Equal("rejected: wrong team", stored.Detail);
        Assert.Single(kit.Halo.Posts("/api/Actions"));
        Assert.Empty(kit.Halo.Posts("/api/Tickets"));
        Assert.Equal(1, kit.Metrics.ProposalsRejected);
    }

    [Fact]
    public async Task Note_approvals_are_refused_when_the_service_agent_is_unknown() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AgentMeStatus = System.Net.HttpStatusCode.Forbidden;
        var proposal = await kit.ProposeAsync(42);
        kit.Halo.AddAction(42, 12, "approve " + proposal.Code);

        Assert.Equal(0, await kit.Approvals.HandleTicketAsync(42, CancellationToken.None));
        Assert.Equal(ProposalStatus.Pending, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task An_approval_note_triggers_execution_through_the_next_ticket_event() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        kit.Halo.AddAction(42, 12, "approve " + proposal.Code);

        var note = await kit.Processor.ProcessAsync(await kit.EventAsync(42, eventNumber: 1032, agentId: 12), CancellationToken.None);

        Assert.Equal("approvals: 1 handled", note);
        Assert.Equal(ProposalStatus.Executed, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task Mcp_approval_records_the_caller_and_binds_to_the_content_hash() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);

        var wrong = await kit.Executor.ApproveAsync(proposal.Code, "mcp:session:abcd", "0000", CancellationToken.None);
        var right = await kit.Executor.ApproveAsync(proposal.Code, "mcp:session:abcd", proposal.ContentHash, CancellationToken.None);

        Assert.Equal(ExecutionOutcome.HashMismatch, wrong.Outcome);
        Assert.Equal(ExecutionOutcome.Executed, right.Outcome);
        Assert.Equal("mcp:session:abcd", right.Proposal!.DecidedBy);
    }

    [Fact]
    public async Task Tampered_content_never_executes() {
        var store = new TamperingStore(new MemoryWorkflowStore(new TestDoubles.ManualTimeProvider()));
        using var kit = WorkflowKit.Create(store: store);
        var proposal = await kit.ProposeAsync(42);
        store.Tamper = true;

        var result = await kit.Executor.ApproveAsync(proposal.Id, "agent:12", null, CancellationToken.None);

        Assert.Equal(ExecutionOutcome.HashMismatch, result.Outcome);
        Assert.Empty(kit.Halo.Posts("/api/Tickets"));
    }

    [Fact]
    public async Task Expired_proposals_cannot_be_approved_and_the_worker_marks_them_expired() {
        using var kit = WorkflowKit.Create();
        var first = await kit.ProposeAsync(42);
        var second = await kit.ProposeAsync(43);
        kit.Clock.Advance(TimeSpan.FromHours(73));

        var result = await kit.Executor.ApproveAsync(first.Id, "agent:12", null, CancellationToken.None);
        await kit.Worker.PollOnceAsync(CancellationToken.None);

        Assert.Equal(ExecutionOutcome.Expired, result.Outcome);
        Assert.Equal(ProposalStatus.Expired, (await kit.Store.GetAsync(WorkflowKit.Tenant, second.Id, CancellationToken.None))!.Status);
        Assert.Equal(2, kit.Metrics.ProposalsExpired);
        Assert.Empty(kit.Halo.Posts("/api/Tickets"));
    }

    [Fact]
    public async Task A_deleted_ticket_fails_the_proposal_instead_of_writing() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        kit.Halo.Tickets.Remove(42);

        var result = await kit.Executor.ApproveAsync(proposal.Id, "agent:12", null, CancellationToken.None);

        Assert.Equal(ExecutionOutcome.Failed, result.Outcome);
        Assert.Contains("no longer exists", result.Message, StringComparison.Ordinal);
        Assert.Equal(ProposalStatus.Failed, result.Proposal!.Status);
        Assert.Empty(kit.Halo.Posts("/api/Tickets"));
    }

    [Fact]
    public async Task The_write_policy_is_respected_for_execution_and_for_the_proposal_note() {
        using var kit = WorkflowKit.Create(policy: new ApiPolicyOptions { Deny = ["POST /Tickets"] });
        var proposal = await kit.ProposeAsync(42);

        var result = await kit.Executor.ApproveAsync(proposal.Id, "agent:12", null, CancellationToken.None);

        Assert.Equal(ExecutionOutcome.Failed, result.Outcome);
        Assert.Contains("HALOPSA_API_DENY", result.Message, StringComparison.Ordinal);
        Assert.Empty(kit.Halo.Posts("/api/Tickets"));

        using var readOnly = WorkflowKit.Create(policy: new ApiPolicyOptions { ReadOnly = true });
        readOnly.Halo.AddTicket(50);
        readOnly.Model.Propose(WorkflowKit.Proposal());
        var note = await readOnly.Processor.ProcessAsync(await readOnly.EventAsync(50), CancellationToken.None);
        Assert.StartsWith("refused: the write policy denies POST /Actions", note, StringComparison.Ordinal);
        Assert.Empty(readOnly.Halo.Posts("/api/Actions"));
    }

    [Fact]
    public async Task Concurrent_approvals_execute_exactly_once() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => kit.Executor.ApproveAsync(proposal.Id, "agent:" + i, null, CancellationToken.None))));

        Assert.Single(results, r => r.Outcome == ExecutionOutcome.Executed);
        Assert.Equal(7, results.Count(r => r.Outcome == ExecutionOutcome.AlreadyDecided));
        Assert.Single(kit.Halo.Posts("/api/Tickets"));
    }

    [Fact]
    public async Task A_decided_proposal_cannot_be_rejected_or_approved_again() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        await kit.Executor.RejectAsync(proposal.Id, "mcp:session:x", null, CancellationToken.None);

        var approve = await kit.Executor.ApproveAsync(proposal.Id, "agent:12", null, CancellationToken.None);
        var reject = await kit.Executor.RejectAsync(proposal.Id, "agent:12", null, CancellationToken.None);

        Assert.Equal(ExecutionOutcome.AlreadyDecided, approve.Outcome);
        Assert.Equal(ExecutionOutcome.AlreadyDecided, reject.Outcome);
        Assert.Empty(kit.Halo.Posts("/api/Tickets"));
    }

    [Fact]
    public async Task Expiry_sweeps_are_throttled_between_frequent_polls() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);

        // First poll runs an expiry sweep at T0.
        await kit.Worker.PollOnceAsync(CancellationToken.None);
        // Advance just past proposal TTL (72h) minus 30s, then sweep; then advance 35s (< 1 min throttle).
        kit.Clock.Advance(TimeSpan.FromHours(72) - TimeSpan.FromSeconds(30));
        await kit.Worker.PollOnceAsync(CancellationToken.None);
        Assert.Equal(0, kit.Metrics.ProposalsExpired);

        kit.Clock.Advance(TimeSpan.FromSeconds(35));
        await kit.Worker.PollOnceAsync(CancellationToken.None);
        Assert.Equal(0, kit.Metrics.ProposalsExpired);

        // Once a full minute passes since the last sweep, expiry runs.
        kit.Clock.Advance(TimeSpan.FromSeconds(30));
        await kit.Worker.PollOnceAsync(CancellationToken.None);
        Assert.Equal(1, kit.Metrics.ProposalsExpired);
        Assert.Equal(ProposalStatus.Expired, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task WorkflowHalo_caches_reference_lookups_while_keeping_ticket_reads_uncached() {
        using var kit = WorkflowKit.Create();
        kit.Halo.AddTicket(42);
        var cache = new HaloPsaMcp.Modules.HaloPsa.Caching.HaloPsaReadCache(
            HaloPsaReadCacheTests.Options("reference,entity,list"), NullLoggerFactory.Instance);
        var http = new SingleHttpClientFactory(new HttpClient(kit.Halo));
        using var tokens = new WorkflowTokenProvider(WorkflowKit.Config, kit.Options, http,
            kit.Clock, kit.Logs.CreateLogger<WorkflowTokenProvider>());
        var halo = new WorkflowHalo(WorkflowKit.Config, kit.Options, tokens, http, kit.Logs, cache);

        await halo.RunReferenceAsync(c => HaloPsaMcp.Modules.Mcp.HaloPsaMcpTools.TeamValuesAsync(c, CancellationToken.None), CancellationToken.None);
        await halo.RunReferenceAsync(c => HaloPsaMcp.Modules.Mcp.HaloPsaMcpTools.TeamValuesAsync(c, CancellationToken.None), CancellationToken.None);
        await halo.TicketAsync(42, CancellationToken.None);
        await halo.TicketAsync(42, CancellationToken.None);

        Assert.Equal(1, kit.Halo.Requests.Count(r => r.Path == "/api/Team"));
        Assert.Equal(2, kit.Halo.Requests.Count(r => r.Path == "/api/Tickets/42"));
    }

    private sealed class TamperingStore(IWorkflowStore inner) : IWorkflowStore {
        public bool Tamper { get; set; }

        public Task<WorkflowProposal> CreateAsync(string tenant, WorkflowProposal proposal, CancellationToken cancellationToken) =>
            inner.CreateAsync(tenant, proposal, cancellationToken);

        public async Task<WorkflowProposal?> GetAsync(string tenant, string idOrCode, CancellationToken cancellationToken) {
            var proposal = await inner.GetAsync(tenant, idOrCode, cancellationToken);
            return Tamper && proposal is not null ? proposal with { Changes = proposal.Changes with { AgentId = 666 } } : proposal;
        }

        public Task<IReadOnlyList<WorkflowProposal>> ListAsync(string tenant, ProposalQuery query, CancellationToken cancellationToken) =>
            inner.ListAsync(tenant, query, cancellationToken);

        public Task<ProposalTransition> TransitionAsync(string tenant, string id, ProposalStatus from, ProposalStatus to, string by, string? detail,
            string? expectedHash, CancellationToken cancellationToken) =>
            inner.TransitionAsync(tenant, id, from, to, by, detail, expectedHash, cancellationToken);

        public Task SetNoteActionAsync(string tenant, string id, int actionId, CancellationToken cancellationToken) =>
            inner.SetNoteActionAsync(tenant, id, actionId, cancellationToken);

        public Task<bool> TryStartRunAsync(string tenant, string eventId, CancellationToken cancellationToken) =>
            inner.TryStartRunAsync(tenant, eventId, cancellationToken);

        public Task<bool> TryConsumeDailyRunAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken) =>
            inner.TryConsumeDailyRunAsync(tenant, day, max, cancellationToken);
    }
}
