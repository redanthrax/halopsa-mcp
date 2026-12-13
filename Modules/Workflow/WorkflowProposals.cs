using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HaloPsaMcp.Modules.Workflow;

internal enum ProposalStatus {
    Pending,
    Executing,
    Executed,
    Rejected,
    Expired,
    Failed
}

internal sealed record ProposedChanges {
    [JsonPropertyName("category_1")] public string? Category1 { get; init; }
    [JsonPropertyName("category_2")] public string? Category2 { get; init; }
    [JsonPropertyName("category_3")] public string? Category3 { get; init; }
    [JsonPropertyName("category_4")] public string? Category4 { get; init; }
    [JsonPropertyName("priority_id")] public int? PriorityId { get; init; }
    [JsonPropertyName("team")] public string? Team { get; init; }
    [JsonPropertyName("agent_id")] public int? AgentId { get; init; }
    [JsonPropertyName("ticket_type_id")] public int? TicketTypeId { get; init; }
    [JsonPropertyName("outcome_id")] public int? OutcomeId { get; init; }
    [JsonPropertyName("new_status_id")] public int? NewStatusId { get; init; }

    [JsonIgnore]
    public bool ChangesTicketFields =>
        new object?[] { Category1, Category2, Category3, Category4, PriorityId, Team, AgentId, TicketTypeId }.Any(v => v is not null);

    [JsonIgnore]
    public bool IsEmpty => !ChangesTicketFields && OutcomeId is null && NewStatusId is null;
}

internal sealed record ProposalDraft(string Reasoning, ProposedChanges Changes, string? PrivateNote, string? DraftReply);

internal sealed record WorkflowProposal {
    public required string Id { get; init; }
    public required string Code { get; init; }
    public required int TicketId { get; init; }
    public required string EventId { get; init; }
    public required string Rule { get; init; }
    public required string Model { get; init; }
    public required string Reasoning { get; init; }
    public required ProposedChanges Changes { get; init; }
    public string? PrivateNote { get; init; }
    public string? DraftReply { get; init; }
    public required string ContentHash { get; init; }
    public int? TicketStatusId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public ProposalStatus Status { get; init; }
    public int? NoteActionId { get; init; }
    public string? DecidedBy { get; init; }
    public DateTimeOffset? DecidedAt { get; init; }
    public string? Detail { get; init; }

    public WorkflowProposal Effective(DateTimeOffset now) => Status == ProposalStatus.Pending && now >= ExpiresAt
        ? this with { Status = ProposalStatus.Expired }
        : this;

    public static string Hash(int ticketId, ProposedChanges changes, string? privateNote, string? draftReply, string reasoning) {
        var canonical = JsonSerializer.Serialize(new object?[] { ticketId, changes, privateNote, draftReply, reasoning }, ProposalJson.Options);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public string ComputeHash() => Hash(TicketId, Changes, PrivateNote, DraftReply, Reasoning);
}

internal static partial class ProposalIds {
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    internal static string NewId() => "wp_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    internal static string NewCode() =>
        "WF-" + new string([.. Enumerable.Range(0, 6).Select(_ => CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)])]);

    internal static bool IsId(string? value) => value is not null && IdPattern().IsMatch(value);

    internal static bool IsCode(string? value) => value is not null && CodePattern().IsMatch(value);

    [GeneratedRegex("^wp_[0-9a-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex("^WF-[A-HJ-NP-Z2-9]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
}

internal static class ProposalJson {
    internal static readonly JsonSerializerOptions Options = new() {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };
}

internal enum TransitionOutcome {
    Done,
    NotFound,
    WrongState,
    Expired,
    HashMismatch
}

internal sealed record ProposalTransition(TransitionOutcome Outcome, WorkflowProposal? Proposal);

internal sealed record ProposalQuery(int? TicketId, IReadOnlySet<ProposalStatus>? Statuses, int Limit);

internal interface IWorkflowStore {
    /// <summary>Stores the proposal, or returns the one already stored for its event so retries don't duplicate it.</summary>
    Task<WorkflowProposal> CreateAsync(string tenant, WorkflowProposal proposal, CancellationToken cancellationToken);

    Task<WorkflowProposal?> GetAsync(string tenant, string idOrCode, CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkflowProposal>> ListAsync(string tenant, ProposalQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Moves a proposal from <paramref name="from"/> to <paramref name="to"/>. A pending proposal past its expiry becomes
    /// expired instead (reported as <see cref="TransitionOutcome.Expired"/> unless <paramref name="to"/> is expired).
    /// </summary>
    Task<ProposalTransition> TransitionAsync(
        string tenant, string id, ProposalStatus from, ProposalStatus to, string by, string? detail, string? expectedHash,
        CancellationToken cancellationToken);

    Task SetNoteActionAsync(string tenant, string id, int actionId, CancellationToken cancellationToken);

    /// <summary>True the first time it is called for an event: the marker that stops a second model run for it.</summary>
    Task<bool> TryStartRunAsync(string tenant, string eventId, CancellationToken cancellationToken);

    Task<bool> TryConsumeDailyRunAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken);
}

internal sealed class MemoryWorkflowStore(TimeProvider clock) : IWorkflowStore {
    internal static readonly TimeSpan RetentionAfterExpiry = TimeSpan.FromDays(7);
    internal static readonly TimeSpan RunMarkerLifetime = TimeSpan.FromDays(8);
    private const int DayRetentionDays = 7;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, TenantState> _tenants = new(StringComparer.Ordinal);

    private sealed class TenantState {
        public Dictionary<string, WorkflowProposal> Proposals { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> Runs { get; } = new(StringComparer.Ordinal);
        public Dictionary<DateOnly, int> Days { get; } = [];
    }

    public Task<WorkflowProposal> CreateAsync(string tenant, WorkflowProposal proposal, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(proposal);
        var now = clock.GetUtcNow();
        lock (_gate) {
            var state = Tenant(tenant);
            Prune(state, now);
            if (state.Proposals.Values.FirstOrDefault(p => p.EventId == proposal.EventId) is { } existing) {
                return Task.FromResult(existing);
            }
            var stored = proposal;
            while (state.Proposals.ContainsKey(stored.Id) || state.Proposals.Values.Any(p => p.Code == stored.Code)) {
                stored = stored with { Id = ProposalIds.NewId(), Code = ProposalIds.NewCode() };
            }
            state.Proposals[stored.Id] = stored;
            return Task.FromResult(stored);
        }
    }

    public Task<WorkflowProposal?> GetAsync(string tenant, string idOrCode, CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        lock (_gate) {
            return Task.FromResult(Find(Tenant(tenant), idOrCode)?.Effective(now));
        }
    }

    public Task<IReadOnlyList<WorkflowProposal>> ListAsync(string tenant, ProposalQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        var now = clock.GetUtcNow();
        lock (_gate) {
            IReadOnlyList<WorkflowProposal> list = [.. Tenant(tenant).Proposals.Values
                .Select(p => p.Effective(now))
                .Where(p => query.TicketId is not { } t || p.TicketId == t)
                .Where(p => query.Statuses is null || query.Statuses.Contains(p.Status))
                .OrderByDescending(p => p.CreatedAt)
                .Take(query.Limit)];
            return Task.FromResult(list);
        }
    }

    public Task<ProposalTransition> TransitionAsync(
        string tenant, string id, ProposalStatus from, ProposalStatus to, string by, string? detail, string? expectedHash,
        CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        lock (_gate) {
            var state = Tenant(tenant);
            if (Find(state, id) is not { } current) {
                return Task.FromResult(new ProposalTransition(TransitionOutcome.NotFound, null));
            }
            if (current.Status != from) {
                return Task.FromResult(new ProposalTransition(TransitionOutcome.WrongState, current.Effective(now)));
            }
            if (from == ProposalStatus.Pending && now >= current.ExpiresAt) {
                var expired = current with { Status = ProposalStatus.Expired, DecidedAt = now, DecidedBy = "expiry" };
                state.Proposals[current.Id] = expired;
                return Task.FromResult(new ProposalTransition(to == ProposalStatus.Expired ? TransitionOutcome.Done : TransitionOutcome.Expired, expired));
            }
            if (to == ProposalStatus.Expired) {
                return Task.FromResult(new ProposalTransition(TransitionOutcome.WrongState, current));
            }
            if (expectedHash is not null && !string.Equals(expectedHash, current.ContentHash, StringComparison.Ordinal)) {
                return Task.FromResult(new ProposalTransition(TransitionOutcome.HashMismatch, current));
            }
            var deciding = from == ProposalStatus.Pending;
            var changed = current with {
                Status = to,
                DecidedBy = deciding ? by : current.DecidedBy,
                DecidedAt = deciding ? now : current.DecidedAt,
                Detail = detail ?? current.Detail
            };
            state.Proposals[current.Id] = changed;
            return Task.FromResult(new ProposalTransition(TransitionOutcome.Done, changed));
        }
    }

    public Task SetNoteActionAsync(string tenant, string id, int actionId, CancellationToken cancellationToken) {
        lock (_gate) {
            var state = Tenant(tenant);
            if (Find(state, id) is { } current) {
                state.Proposals[current.Id] = current with { NoteActionId = actionId };
            }
        }
        return Task.CompletedTask;
    }

    public Task<bool> TryStartRunAsync(string tenant, string eventId, CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        lock (_gate) {
            var state = Tenant(tenant);
            Prune(state, now);
            return Task.FromResult(state.Runs.TryAdd(eventId, now));
        }
    }

    public Task<bool> TryConsumeDailyRunAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        lock (_gate) {
            var state = Tenant(tenant);
            Prune(state, now);
            var days = state.Days;
            var used = days.GetValueOrDefault(day);
            if (used >= max) {
                return Task.FromResult(false);
            }
            days[day] = used + 1;
            return Task.FromResult(true);
        }
    }

    private static void Prune(TenantState state, DateTimeOffset now) {
        var staleProposals = state.Proposals
            .Where(kv => (kv.Value.DecidedAt ?? kv.Value.ExpiresAt) + RetentionAfterExpiry <= now)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var id in staleProposals) {
            state.Proposals.Remove(id);
        }
        var staleRuns = state.Runs
            .Where(kv => kv.Value + RunMarkerLifetime <= now)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var run in staleRuns) {
            state.Runs.Remove(run);
        }
        var cutoffDay = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-DayRetentionDays);
        var staleDays = state.Days.Keys.Where(d => d < cutoffDay).ToList();
        foreach (var day in staleDays) {
            state.Days.Remove(day);
        }
    }

    private static WorkflowProposal? Find(TenantState state, string idOrCode) =>
        state.Proposals.TryGetValue(idOrCode, out var byId) ? byId : state.Proposals.Values.FirstOrDefault(p => p.Code == idOrCode);

    private TenantState Tenant(string tenant) {
        if (!_tenants.TryGetValue(tenant, out var state)) {
            state = new TenantState();
            _tenants[tenant] = state;
        }
        return state;
    }
}
