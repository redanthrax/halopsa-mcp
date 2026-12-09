using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StackExchange.Redis;

namespace HaloPsaMcp.Modules.Workflow;

internal sealed class RedisWorkflowStore(IConnectionMultiplexer redis, WorkflowOptions options, TimeProvider clock) : IWorkflowStore {
    internal const string KeyPrefix = "halopsa:workflow:";
    private const int ListScan = 500;
    private static readonly TimeSpan RunMarkerLifetime = TimeSpan.FromDays(8);

    private const string CreateScript = """
        local existing = redis.call('GET', KEYS[1])
        if existing then return {'existing', existing} end
        if redis.call('EXISTS', KEYS[2]) == 1 or redis.call('EXISTS', KEYS[3]) == 1 then return {'collision', ''} end
        local fields = {}
        for i = 5, #ARGV do fields[#fields + 1] = ARGV[i] end
        redis.call('HSET', KEYS[3], unpack(fields))
        redis.call('PEXPIRE', KEYS[3], ARGV[3])
        redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[3])
        redis.call('SET', KEYS[2], ARGV[1], 'PX', ARGV[3])
        redis.call('SADD', KEYS[4], ARGV[1])
        redis.call('PEXPIRE', KEYS[4], ARGV[3])
        redis.call('ZADD', KEYS[5], ARGV[4], ARGV[1])
        redis.call('PEXPIRE', KEYS[5], ARGV[3])
        return {'created', ARGV[1]}
        """;

    private const string TransitionScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return 'missing' end
        if redis.call('HGET', KEYS[1], 'status') ~= ARGV[1] then return 'state' end
        if ARGV[1] == 'pending' and tonumber(redis.call('HGET', KEYS[1], 'expires_at')) <= tonumber(ARGV[6]) then
          redis.call('HSET', KEYS[1], 'status', 'expired', 'decided_by', 'expiry', 'decided_at', ARGV[6])
          if ARGV[2] == 'expired' then return 'ok' end
          return 'expired'
        end
        if ARGV[2] == 'expired' then return 'state' end
        if ARGV[5] ~= '' and redis.call('HGET', KEYS[1], 'hash') ~= ARGV[5] then return 'hash' end
        redis.call('HSET', KEYS[1], 'status', ARGV[2])
        if ARGV[1] == 'pending' then redis.call('HSET', KEYS[1], 'decided_by', ARGV[3], 'decided_at', ARGV[6]) end
        if ARGV[4] ~= '' then redis.call('HSET', KEYS[1], 'detail', ARGV[4]) end
        return 'ok'
        """;

    private const string NoteScript = """
        if redis.call('EXISTS', KEYS[1]) == 1 then redis.call('HSET', KEYS[1], 'note_action_id', ARGV[1]) end
        return 1
        """;

    private const string DayScript = """
        local n = redis.call('INCR', KEYS[1])
        if n == 1 then redis.call('PEXPIRE', KEYS[1], ARGV[2]) end
        if n > tonumber(ARGV[1]) then
          redis.call('DECR', KEYS[1])
          return 0
        end
        return 1
        """;

    private TimeSpan Retention => options.ProposalTtl + TimeSpan.FromDays(7);

    public async Task<WorkflowProposal> CreateAsync(string tenant, WorkflowProposal proposal, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(proposal);
        var keys = new TenantKeys(tenant);
        var db = redis.GetDatabase();
        var stored = proposal;
        for (var attempt = 0; attempt < 5; attempt++) {
            var args = new List<RedisValue> {
                stored.Id, stored.Code, (long)Retention.TotalMilliseconds, stored.CreatedAt.ToUnixTimeMilliseconds()
            };
            args.AddRange(ToHash(stored).SelectMany(f => new[] { (RedisValue)f.Name, f.Value }));
            var result = (RedisResult[])(await db.ScriptEvaluateAsync(CreateScript,
                    [keys.Event(stored.EventId), keys.Code(stored.Code), keys.Proposal(stored.Id), keys.Ticket(stored.TicketId), keys.All],
                    [.. args])
                .WaitAsync(cancellationToken).ConfigureAwait(false))!;
            switch ((string?)result[0]) {
                case "created":
                    return stored;
                case "existing":
                    return await LoadAsync(db, keys, (string)result[1]!, cancellationToken).ConfigureAwait(false) ?? stored;
                default:
                    stored = stored with { Id = ProposalIds.NewId(), Code = ProposalIds.NewCode() };
                    break;
            }
        }
        throw new InvalidOperationException("Couldn't allocate a unique proposal code.");
    }

    public async Task<WorkflowProposal?> GetAsync(string tenant, string idOrCode, CancellationToken cancellationToken) {
        var keys = new TenantKeys(tenant);
        var db = redis.GetDatabase();
        var id = ProposalIds.IsCode(idOrCode)
            ? (string?)await db.StringGetAsync(keys.Code(idOrCode)).WaitAsync(cancellationToken).ConfigureAwait(false)
            : idOrCode;
        if (!ProposalIds.IsId(id)) {
            return null;
        }
        return (await LoadAsync(db, keys, id!, cancellationToken).ConfigureAwait(false))?.Effective(clock.GetUtcNow());
    }

    public async Task<IReadOnlyList<WorkflowProposal>> ListAsync(string tenant, ProposalQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        var keys = new TenantKeys(tenant);
        var db = redis.GetDatabase();
        var ids = query.TicketId is { } ticketId
            ? await db.SetMembersAsync(keys.Ticket(ticketId)).WaitAsync(cancellationToken).ConfigureAwait(false)
            : await db.SortedSetRangeByRankAsync(keys.All, 0, ListScan - 1, Order.Descending).WaitAsync(cancellationToken).ConfigureAwait(false);
        var loaded = await Task.WhenAll(ids.Select(id => LoadAsync(db, keys, id.ToString(), cancellationToken))).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        return [.. loaded.OfType<WorkflowProposal>()
            .Select(p => p.Effective(now))
            .Where(p => query.Statuses is null || query.Statuses.Contains(p.Status))
            .OrderByDescending(p => p.CreatedAt)
            .Take(query.Limit)];
    }

    public async Task<ProposalTransition> TransitionAsync(
        string tenant, string id, ProposalStatus from, ProposalStatus to, string by, string? detail, string? expectedHash,
        CancellationToken cancellationToken) {
        if (!ProposalIds.IsId(id)) {
            return new(TransitionOutcome.NotFound, null);
        }
        var keys = new TenantKeys(tenant);
        var db = redis.GetDatabase();
        var outcome = (string?)await db.ScriptEvaluateAsync(TransitionScript, [keys.Proposal(id)], [
                Name(from), Name(to), by, detail ?? "", expectedHash ?? "", clock.GetUtcNow().ToUnixTimeMilliseconds()
            ]).WaitAsync(cancellationToken).ConfigureAwait(false);
        var proposal = await LoadAsync(db, keys, id, cancellationToken).ConfigureAwait(false);
        return outcome switch {
            "ok" => new(TransitionOutcome.Done, proposal),
            "state" => new(TransitionOutcome.WrongState, proposal?.Effective(clock.GetUtcNow())),
            "expired" => new(TransitionOutcome.Expired, proposal),
            "hash" => new(TransitionOutcome.HashMismatch, proposal),
            _ => new(TransitionOutcome.NotFound, null)
        };
    }

    public async Task SetNoteActionAsync(string tenant, string id, int actionId, CancellationToken cancellationToken) {
        var keys = new TenantKeys(tenant);
        await redis.GetDatabase().ScriptEvaluateAsync(NoteScript, [keys.Proposal(id)], [actionId])
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryStartRunAsync(string tenant, string eventId, CancellationToken cancellationToken) =>
        await redis.GetDatabase().StringSetAsync(new TenantKeys(tenant).Run(eventId), 1, RunMarkerLifetime, When.NotExists)
            .WaitAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> TryConsumeDailyRunAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken) =>
        (long)await redis.GetDatabase().ScriptEvaluateAsync(DayScript, [new TenantKeys(tenant).Day(day)],
                [max, (long)TimeSpan.FromDays(2).TotalMilliseconds])
            .WaitAsync(cancellationToken).ConfigureAwait(false) == 1;

    private static async Task<WorkflowProposal?> LoadAsync(IDatabase db, TenantKeys keys, string id, CancellationToken cancellationToken) {
        var hash = await db.HashGetAllAsync(keys.Proposal(id)).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (hash.Length == 0) {
            return null;
        }
        var values = hash.ToDictionary(h => h.Name.ToString(), h => h.Value, StringComparer.Ordinal);
        string? Text(string name) => values.TryGetValue(name, out var v) && !v.IsNullOrEmpty ? v.ToString() : null;
        long? Long(string name) => Text(name) is { } s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        var content = JsonSerializer.Deserialize<WorkflowProposal>(Text("json") ?? "null", ProposalJson.Options);
        return content is null ? null : content with {
            Status = Enum.TryParse<ProposalStatus>(Text("status"), ignoreCase: true, out var status) ? status : ProposalStatus.Failed,
            NoteActionId = Long("note_action_id") is { } note ? (int)note : null,
            DecidedBy = Text("decided_by"),
            DecidedAt = Long("decided_at") is { } at ? DateTimeOffset.FromUnixTimeMilliseconds(at) : null,
            Detail = Text("detail")
        };
    }

    private static IEnumerable<(string Name, RedisValue Value)> ToHash(WorkflowProposal proposal) => [
        ("json", JsonSerializer.Serialize(proposal with { Status = ProposalStatus.Pending, NoteActionId = null }, ProposalJson.Options)),
        ("status", Name(ProposalStatus.Pending)),
        ("hash", proposal.ContentHash),
        ("expires_at", proposal.ExpiresAt.ToUnixTimeMilliseconds())
    ];

    private static string Name(ProposalStatus status) => status.ToString().ToLowerInvariant();

    // The tenant is hashed, so no tenant URL appears in key names; the {braces} keep a tenant's keys in one cluster slot.
    private sealed class TenantKeys(string tenant) {
        private readonly string _root = KeyPrefix + "{" + Hash(tenant)[..32] + "}:";

        public RedisKey All => _root + "all";
        public RedisKey Proposal(string id) => _root + "p:" + id;
        public RedisKey Code(string code) => _root + "code:" + code;
        public RedisKey Event(string eventId) => _root + "event:" + Hash(eventId);
        public RedisKey Ticket(int ticketId) => _root + "t:" + ticketId.ToString(CultureInfo.InvariantCulture);
        public RedisKey Run(string eventId) => _root + "run:" + Hash(eventId);
        public RedisKey Day(DateOnly day) => _root + "day:" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
