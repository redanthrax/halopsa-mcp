using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.Mcp;
using HaloPsaMcp.Modules.Workflow;
using HaloPsaMcp.Tests.TestDoubles;
using StackExchange.Redis;
using Xunit;

namespace HaloPsaMcp.Tests;

internal static class WorkflowStoreContract {
    internal const string Tenant = "https://test.halopsa.com|test";

    internal static WorkflowProposal Proposal(TimeProvider clock, string eventId = "ev_1", int ticketId = 42) {
        var changes = new ProposedChanges { PriorityId = 3, Team = "Hardware" };
        var now = clock.GetUtcNow();
        return new WorkflowProposal {
            Id = ProposalIds.NewId(), Code = ProposalIds.NewCode(), TicketId = ticketId, EventId = eventId, Rule = "triage", Model = "m",
            Reasoning = "r", Changes = changes, PrivateNote = "n", ContentHash = WorkflowProposal.Hash(ticketId, changes, "n", null, "r"),
            CreatedAt = now, ExpiresAt = now.AddHours(72), Status = ProposalStatus.Pending
        };
    }

    internal static async Task Creates_once_per_event_and_finds_by_id_or_code(IWorkflowStore store, TimeProvider clock) {
        var created = await store.CreateAsync(Tenant, Proposal(clock), CancellationToken.None);
        var retried = await store.CreateAsync(Tenant, Proposal(clock), CancellationToken.None);

        Assert.Equal(created.Id, retried.Id);
        Assert.Equal(created.Id, (await store.GetAsync(Tenant, created.Code, CancellationToken.None))!.Id);
        Assert.Equal(created.ContentHash, (await store.GetAsync(Tenant, created.Id, CancellationToken.None))!.ComputeHash());
        Assert.Null(await store.GetAsync("other|tenant", created.Id, CancellationToken.None));
        Assert.Single(await store.ListAsync(Tenant, new ProposalQuery(42, null, 10), CancellationToken.None));
        await store.SetNoteActionAsync(Tenant, created.Id, 1234, CancellationToken.None);
        Assert.Equal(1234, (await store.GetAsync(Tenant, created.Id, CancellationToken.None))!.NoteActionId);
    }

    internal static async Task Transitions_are_exactly_once(IWorkflowStore first, IWorkflowStore second, TimeProvider clock) {
        var created = await first.CreateAsync(Tenant, Proposal(clock), CancellationToken.None);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() => (i % 2 == 0 ? first : second).TransitionAsync(
            Tenant, created.Id, ProposalStatus.Pending, ProposalStatus.Executing, "agent:" + i, null, null, CancellationToken.None))));

        Assert.Single(attempts, a => a.Outcome == TransitionOutcome.Done);
        Assert.Equal(9, attempts.Count(a => a.Outcome == TransitionOutcome.WrongState));
        var done = await second.TransitionAsync(Tenant, created.Id, ProposalStatus.Executing, ProposalStatus.Executed, "x", "applied", null, CancellationToken.None);
        Assert.Equal(TransitionOutcome.Done, done.Outcome);
        Assert.Equal(ProposalStatus.Executed, done.Proposal!.Status);
        Assert.Equal("applied", done.Proposal.Detail);
        Assert.StartsWith("agent:", done.Proposal.DecidedBy, StringComparison.Ordinal);
    }

    internal static async Task Binds_to_the_hash_and_expires(IWorkflowStore store, ManualTimeProvider clock) {
        var created = await store.CreateAsync(Tenant, Proposal(clock), CancellationToken.None);

        var mismatch = await store.TransitionAsync(Tenant, created.Id, ProposalStatus.Pending, ProposalStatus.Executing, "a", null, "bad", CancellationToken.None);
        Assert.Equal(TransitionOutcome.HashMismatch, mismatch.Outcome);
        clock.Advance(TimeSpan.FromHours(73));
        Assert.Equal(ProposalStatus.Expired, (await store.GetAsync(Tenant, created.Id, CancellationToken.None))!.Status);
        var late = await store.TransitionAsync(Tenant, created.Id, ProposalStatus.Pending, ProposalStatus.Executing, "a", null, created.ContentHash,
            CancellationToken.None);

        Assert.Equal(TransitionOutcome.Expired, late.Outcome);
        Assert.Equal(ProposalStatus.Expired, late.Proposal!.Status);
    }

    internal static async Task Marks_runs_and_caps_the_day(IWorkflowStore store) {
        Assert.True(await store.TryStartRunAsync(Tenant, "ev_9", CancellationToken.None));
        Assert.False(await store.TryStartRunAsync(Tenant, "ev_9", CancellationToken.None));
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        Assert.True(await store.TryConsumeDailyRunAsync(Tenant, day, 2, CancellationToken.None));
        Assert.True(await store.TryConsumeDailyRunAsync(Tenant, day, 2, CancellationToken.None));
        Assert.False(await store.TryConsumeDailyRunAsync(Tenant, day, 2, CancellationToken.None));
        Assert.True(await store.TryConsumeDailyRunAsync(Tenant, day.AddDays(1), 2, CancellationToken.None));
    }
}

public sealed class MemoryWorkflowStoreTests {
    private readonly ManualTimeProvider _clock = new();

    [Fact]
    public Task Creates_once_per_event() => WorkflowStoreContract.Creates_once_per_event_and_finds_by_id_or_code(new MemoryWorkflowStore(_clock), _clock);

    [Fact]
    public Task Transitions_are_exactly_once() {
        var store = new MemoryWorkflowStore(_clock);
        return WorkflowStoreContract.Transitions_are_exactly_once(store, store, _clock);
    }

    [Fact]
    public Task Binds_to_the_hash_and_expires() => WorkflowStoreContract.Binds_to_the_hash_and_expires(new MemoryWorkflowStore(_clock), _clock);

    [Fact]
    public Task Marks_runs_and_caps_the_day() => WorkflowStoreContract.Marks_runs_and_caps_the_day(new MemoryWorkflowStore(_clock));

    [Fact]
    public async Task Prunes_stale_proposals_runs_and_daily_counters() {
        var store = new MemoryWorkflowStore(_clock);
        var old = await store.CreateAsync(WorkflowStoreContract.Tenant, WorkflowStoreContract.Proposal(_clock, eventId: "ev_old"), CancellationToken.None);
        Assert.True(await store.TryStartRunAsync(WorkflowStoreContract.Tenant, "ev_old", CancellationToken.None));
        var oldDay = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        Assert.True(await store.TryConsumeDailyRunAsync(WorkflowStoreContract.Tenant, oldDay, 1, CancellationToken.None));

        // Advance past Expiry (72h) + RetentionAfterExpiry (7d) and RunMarkerLifetime (8d).
        _clock.Advance(TimeSpan.FromDays(11));

        // Trigger pruning via a fresh write.
        var fresh = await store.CreateAsync(WorkflowStoreContract.Tenant, WorkflowStoreContract.Proposal(_clock, eventId: "ev_new"), CancellationToken.None);
        Assert.NotNull(fresh);
        Assert.Null(await store.GetAsync(WorkflowStoreContract.Tenant, old.Id, CancellationToken.None));
        Assert.True(await store.TryStartRunAsync(WorkflowStoreContract.Tenant, "ev_old", CancellationToken.None));
    }
}

[Collection("ProcessState")]
public sealed class RedisWorkflowStoreTests : IAsyncLifetime {
    private readonly ManualTimeProvider _clock = new();
    private ConnectionMultiplexer? _redis;
    private ConnectionMultiplexer? _otherReplica;

    public async Task InitializeAsync() {
        if (string.IsNullOrWhiteSpace(RedisTokenStoreTests.ConnectionString)) {
            return;
        }
        _redis = await ConnectionMultiplexer.ConnectAsync(RedisTokenStoreTests.ConnectionString);
        _otherReplica = await ConnectionMultiplexer.ConnectAsync(RedisTokenStoreTests.ConnectionString);
        await _redis.GetServer(_redis.GetEndPoints()[0]).FlushDatabaseAsync(_redis.GetDatabase().Database);
    }

    public async Task DisposeAsync() {
        if (_redis is not null) {
            await _redis.DisposeAsync();
        }
        if (_otherReplica is not null) {
            await _otherReplica.DisposeAsync();
        }
    }

    private RedisWorkflowStore Store(ConnectionMultiplexer? redis = null) =>
        new(redis ?? _redis!, WorkflowKit.DefaultOptions(), _clock);

    [RedisFact]
    public Task Creates_once_per_event() => WorkflowStoreContract.Creates_once_per_event_and_finds_by_id_or_code(Store(), _clock);

    [RedisFact]
    public Task Transitions_from_two_replicas_are_exactly_once() =>
        WorkflowStoreContract.Transitions_are_exactly_once(Store(), Store(_otherReplica), _clock);

    [RedisFact]
    public Task Binds_to_the_hash_and_expires() => WorkflowStoreContract.Binds_to_the_hash_and_expires(Store(), _clock);

    [RedisFact]
    public Task Marks_runs_and_caps_the_day() => WorkflowStoreContract.Marks_runs_and_caps_the_day(Store());

    [RedisFact]
    public async Task Concurrent_approvals_on_two_replicas_execute_once() {
        using var first = WorkflowKit.Create(store: Store(), clock: _clock);
        var proposal = await first.ProposeAsync(42);
        using var second = WorkflowKit.Create(store: Store(_otherReplica), clock: _clock);
        second.Halo.AddTicket(42);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() =>
            (i % 2 == 0 ? first : second).Executor.ApproveAsync(proposal.Id, "agent:" + i, null, CancellationToken.None))));

        Assert.Single(results, r => r.Outcome == ExecutionOutcome.Executed);
        Assert.Equal(1, first.Halo.Posts("/api/Tickets").Count() + second.Halo.Posts("/api/Tickets").Count());
    }

    [RedisFact]
    public async Task Keys_hold_no_tenant_url() {
        await Store().CreateAsync(WorkflowStoreContract.Tenant, WorkflowStoreContract.Proposal(_clock), CancellationToken.None);
        var server = _redis!.GetServer(_redis.GetEndPoints()[0]);

        var keys = new List<string>();
        await foreach (var key in server.KeysAsync(_redis.GetDatabase().Database, RedisWorkflowStore.KeyPrefix + "*")) {
            keys.Add(key.ToString());
        }

        Assert.NotEmpty(keys);
        Assert.DoesNotContain(keys, k => k.Contains("halopsa.com", StringComparison.Ordinal));
    }
}

public sealed class WorkflowMcpToolTests {
    private static readonly ApiPolicy AnyPolicy = new(new ApiPolicyOptions());
    [Fact]
    public async Task Tools_report_not_configured_when_the_worker_is_off() {
        var hub = new WorkflowHub(WorkflowOptions.Disabled, null, null, null);

        var text = await HaloPsaMcpTools.HalopsaWorkflowProposalsList(hub);

        Assert.Contains("\"configured\": false", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_approve_and_reject_through_mcp() {
        using var kit = WorkflowKit.Create();
        var first = await kit.ProposeAsync(42, reply: "DRAFT");
        var second = await kit.ProposeAsync(43);
        var hub = new WorkflowHub(kit.Options, kit.Store, kit.Executor, kit.HaloClient);

        using var listed = JsonDocument.Parse(await HaloPsaMcpTools.HalopsaWorkflowProposalsList(hub));
        var approved = await HaloPsaMcpTools.HalopsaWorkflowProposalApprove(hub, null!, null, AnyPolicy, first.Code.ToLowerInvariant(), first.ContentHash);
        var rejected = await HaloPsaMcpTools.HalopsaWorkflowProposalReject(hub, null!, null, second.Id, "not needed");
        var again = await HaloPsaMcpTools.HalopsaWorkflowProposalApprove(hub, null!, null, AnyPolicy, second.Id);

        Assert.Equal(2, listed.RootElement.GetProperty("count").GetInt32());
        Assert.Contains(listed.RootElement.GetProperty("proposals").EnumerateArray(),
            p => p.TryGetProperty("draft_reply", out var d) && d.GetProperty("never_sent").GetBoolean());
        Assert.Contains("\"result\": \"done\"", approved, StringComparison.Ordinal);
        Assert.Contains("\"decided_by\": \"mcp:stdio\"", approved, StringComparison.Ordinal);
        Assert.Contains("\"result\": \"done\"", rejected, StringComparison.Ordinal);
        Assert.Contains("\"result\": \"already_decided\"", again, StringComparison.Ordinal);
        await Assert.ThrowsAsync<HaloPsaMcp.Modules.HaloPsa.Services.ToolInputException>(() =>
            HaloPsaMcpTools.HalopsaWorkflowProposalApprove(hub, null!, null, AnyPolicy, "not-an-id"));
    }

    [Fact]
    public async Task Approving_asks_the_user_with_the_proposal_and_applies_only_on_confirm() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42, reply: "DRAFT REPLY");
        var hub = new WorkflowHub(kit.Options, kit.Store, kit.Executor, kit.HaloClient);
        await using var user = await ElicitingMcpClient.StartAsync(false, true);

        var declined = await user.RunAsync((server, ct) =>
            HaloPsaMcpTools.HalopsaWorkflowProposalApprove(hub, null!, null, AnyPolicy, proposal.Code, proposal.ContentHash, server, ct));
        var stillPending = await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None);
        var approved = await user.RunAsync((server, ct) =>
            HaloPsaMcpTools.HalopsaWorkflowProposalApprove(hub, null!, null, AnyPolicy, proposal.Id, null, server, ct));

        Assert.Contains("\"result\": \"declined\"", declined, StringComparison.Ordinal);
        Assert.Equal(ProposalStatus.Pending, stillPending!.Status);
        Assert.Contains("\"result\": \"done\"", approved, StringComparison.Ordinal);
        var prompt = user.Prompts.First();
        Assert.Contains(proposal.Code, prompt, StringComparison.Ordinal);
        Assert.Contains("ticket 42", prompt, StringComparison.Ordinal);
        Assert.Contains("DRAFT REPLY", prompt, StringComparison.Ordinal);
        Assert.Equal(2, user.Prompts.Count);
    }

    [Fact]
    public async Task A_cancelled_prompt_or_a_stale_hash_approves_nothing() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        var hub = new WorkflowHub(kit.Options, kit.Store, kit.Executor, kit.HaloClient);
        await using var user = await ElicitingMcpClient.StartAsync();

        var cancelled = await user.RunAsync((server, ct) =>
            HaloPsaMcpTools.HalopsaWorkflowProposalApprove(hub, null!, null, AnyPolicy, proposal.Id, null, server, ct));
        var stale = await user.RunAsync((server, ct) =>
            HaloPsaMcpTools.HalopsaWorkflowProposalApprove(hub, null!, null, AnyPolicy, proposal.Id, new string('0', 64), server, ct));

        Assert.Contains("\"result\": \"declined\"", cancelled, StringComparison.Ordinal);
        Assert.Contains("\"result\": \"content_hash_mismatch\"", stale, StringComparison.Ordinal);
        Assert.Single(user.Prompts);
        Assert.Equal(ProposalStatus.Pending, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task Required_human_confirmation_refuses_approval_when_the_client_cannot_ask() {
        using var kit = WorkflowKit.Create();
        var proposal = await kit.ProposeAsync(42);
        var hub = new WorkflowHub(kit.Options, kit.Store, kit.Executor, kit.HaloClient);
        var policy = new ApiPolicy(new ApiPolicyOptions { RequireHumanConfirmation = true });

        var refused = await HaloPsaMcpTools.HalopsaWorkflowProposalApprove(hub, null!, null, policy, proposal.Id, proposal.ContentHash);

        Assert.Contains("\"result\": \"confirmation_required\"", refused, StringComparison.Ordinal);
        Assert.Contains("requires a person to confirm", refused, StringComparison.Ordinal);
        Assert.Equal(ProposalStatus.Pending, (await kit.Store.GetAsync(WorkflowKit.Tenant, proposal.Id, CancellationToken.None))!.Status);
    }
}
