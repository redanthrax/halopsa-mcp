using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace HaloPsaMcp.Modules.HaloPsa.Events;

/// <summary>
/// Inbox shared by replicas. Per tenant: a sorted set of every entry and one of open (new or claimed) entries,
/// both scored by receipt time, a hash per entry, a dedupe key per delivery and an id sequence. Appends, claims and
/// completions are Lua scripts, so each is atomic across replicas.
/// </summary>
internal sealed class RedisEventInbox(IConnectionMultiplexer redis, EventInboxOptions options, TimeProvider clock) : IEventInbox {
    internal const string KeyPrefix = "halopsa:events:";
    private const int PageSize = 200;

    // Ids start with a sequence so events received in the same millisecond keep their order (equal scores sort by member).
    private const string AppendScript = """
        if redis.call('EXISTS', KEYS[3]) == 1 then return -1 end
        local id = string.format('ev_%010x', redis.call('INCR', KEYS[4])) .. ARGV[7]
        redis.call('SET', KEYS[3], id, 'PX', ARGV[2])
        local fields = {'id', id}
        for i = 8, #ARGV do fields[#fields + 1] = ARGV[i] end
        redis.call('HSET', ARGV[6] .. id, unpack(fields))
        redis.call('PEXPIRE', ARGV[6] .. id, ARGV[3])
        redis.call('ZADD', KEYS[1], ARGV[1], id)
        redis.call('ZADD', KEYS[2], ARGV[1], id)
        local trimmed = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', '(' .. ARGV[4])
        local overflow = redis.call('ZCARD', KEYS[1]) - #trimmed - tonumber(ARGV[5])
        if overflow > 0 then
          for _, id in ipairs(redis.call('ZRANGE', KEYS[1], #trimmed, #trimmed + overflow - 1)) do trimmed[#trimmed + 1] = id end
        end
        for _, id in ipairs(trimmed) do
          redis.call('ZREM', KEYS[1], id)
          redis.call('ZREM', KEYS[2], id)
          redis.call('DEL', ARGV[6] .. id)
        end
        return #trimmed
        """;

    private const string GuardScript = """
        if redis.call('EXISTS', KEYS[1]) == 0 then return 'missing' end
        if redis.call('HGET', KEYS[1], 'status') == 'completed' then return 'completed' end
        if redis.call('HGET', KEYS[1], 'status') == 'claimed' then
          local by = redis.call('HGET', KEYS[1], 'claimed_by')
          local at = tonumber(redis.call('HGET', KEYS[1], 'claimed_at') or '0')
          if by ~= ARGV[1] and at + tonumber(ARGV[3]) > tonumber(ARGV[2]) then return 'taken' end
        end
        """;

    private const string ClaimScript = GuardScript + "\n" + """
        redis.call('HSET', KEYS[1], 'status', 'claimed', 'claimed_by', ARGV[1], 'claimed_at', ARGV[2])
        return 'ok'
        """;

    private const string CompleteScript = GuardScript + "\n" + """
        redis.call('HSET', KEYS[1], 'status', 'completed', 'completed_by', ARGV[1], 'completed_at', ARGV[2])
        if ARGV[5] ~= '' then redis.call('HSET', KEYS[1], 'note', ARGV[5]) end
        redis.call('ZREM', KEYS[2], ARGV[4])
        return 'ok'
        """;

    public async Task<EventAppendResult> AppendAsync(string tenant, IReadOnlyList<InboxDelivery> deliveries, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(deliveries);
        var keys = new TenantKeys(tenant);
        var db = redis.GetDatabase();
        var added = 0;
        var deduped = 0;
        var trimmed = 0;
        foreach (var delivery in deliveries) {
            var now = clock.GetUtcNow();
            var entry = EventEntry.From("", delivery, now);
            var args = new List<RedisValue> {
                now.ToUnixTimeMilliseconds(),
                (long)EventInboxOptions.DedupeWindow.TotalMilliseconds,
                (long)(options.Retention + options.ClaimTimeout).TotalMilliseconds,
                (now - options.Retention).ToUnixTimeMilliseconds(),
                options.MaxEntries,
                keys.EntryPrefix,
                Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))
            };
            args.AddRange(ToHash(entry).SelectMany(f => new[] { (RedisValue)f.Name, f.Value }));
            var result = (long)await db.ScriptEvaluateAsync(AppendScript,
                    [keys.All, keys.Open, keys.Dedupe(delivery.DedupeKey), keys.Sequence], [.. args])
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result < 0) {
                deduped++;
            } else {
                added++;
                trimmed += (int)result;
            }
        }
        return new EventAppendResult(added, deduped, trimmed);
    }

    public async Task<EventPage> ListAsync(string tenant, EventQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        var keys = new TenantKeys(tenant);
        var db = redis.GetDatabase();
        var now = clock.GetUtcNow();
        var cutoff = now - options.Retention;
        var from = query.Since is { } since && since > cutoff ? since : cutoff;
        var set = query.Statuses.Contains(EventStatus.Completed) ? keys.All : keys.Open;
        var matches = new List<EventEntry>();
        for (var skip = 0; matches.Count <= query.Limit; skip += PageSize) {
            var ids = await db.SortedSetRangeByScoreAsync(set, from.ToUnixTimeMilliseconds(), double.PositiveInfinity,
                skip: skip, take: PageSize).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (ids.Length == 0) {
                break;
            }
            var hashes = await Task.WhenAll(ids.Select(id => db.HashGetAllAsync(keys.Entry(id.ToString()))))
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            matches.AddRange(hashes
                .Where(h => h.Length > 0)
                .Select(h => FromHash(h).Effective(now, options.ClaimTimeout))
                .Where(e => query.RecordType is null || e.RecordType == query.RecordType)
                .Where(e => query.Statuses.Contains(e.Status)));
            if (ids.Length < PageSize) {
                break;
            }
        }
        return new EventPage(matches.Take(query.Limit).ToList(), matches.Count > query.Limit);
    }

    public Task<EventChangeResult> ClaimAsync(string tenant, string id, string caller, CancellationToken cancellationToken) =>
        ChangeAsync(tenant, id, ClaimScript, [caller], cancellationToken);

    public Task<EventChangeResult> CompleteAsync(string tenant, string id, string caller, string? note, CancellationToken cancellationToken) =>
        ChangeAsync(tenant, id, CompleteScript, [caller, id, note ?? ""], cancellationToken);

    private async Task<EventChangeResult> ChangeAsync(
        string tenant, string id, string script, RedisValue[] extra, CancellationToken cancellationToken) {
        if (!EventIds.IsValid(id)) {
            return new(EventChangeOutcome.NotFound, null);
        }
        var keys = new TenantKeys(tenant);
        var db = redis.GetDatabase();
        var now = clock.GetUtcNow();
        RedisValue[] args = [extra[0], now.ToUnixTimeMilliseconds(), (long)options.ClaimTimeout.TotalMilliseconds, .. extra[1..]];
        var outcome = (string?)await db.ScriptEvaluateAsync(script, [keys.Entry(id), keys.Open], args)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
        var hash = await db.HashGetAllAsync(keys.Entry(id)).WaitAsync(cancellationToken).ConfigureAwait(false);
        var entry = hash.Length > 0 ? FromHash(hash) : null;
        if (entry is not null && entry.ReceivedAt < now - options.Retention) {
            return new(EventChangeOutcome.NotFound, null);
        }
        return outcome switch {
            "ok" => new(EventChangeOutcome.Done, entry),
            "taken" => new(EventChangeOutcome.ClaimedByOther, entry),
            "completed" => new(EventChangeOutcome.AlreadyCompleted, entry),
            _ => new(EventChangeOutcome.NotFound, null)
        };
    }

    private static IEnumerable<(string Name, RedisValue Value)> ToHash(EventEntry entry) {
        (string, RedisValue)?[] fields = [
            ("record_type", entry.RecordType),
            ("received_at", entry.ReceivedAt.ToUnixTimeMilliseconds()),
            ("status", "new"),
            entry.DeliveryId is { } deliveryId ? ("delivery_id", deliveryId) : null,
            entry.Event is { } name ? ("event", name) : null,
            entry.EventNumber is { } number ? ("event_number", number) : null,
            entry.RecordId is { } recordId ? ("record_id", recordId) : null,
            entry.RelatedTicketIds.Count > 0
                ? ("related_ticket_ids", string.Join(',', entry.RelatedTicketIds.Select(i => i.ToString(CultureInfo.InvariantCulture))))
                : null,
            entry.AgentId is { } agentId ? ("agent_id", agentId) : null,
            entry.Timestamp is { } timestamp ? ("timestamp", timestamp.ToUnixTimeMilliseconds()) : null
        ];
        return fields.OfType<(string, RedisValue)>();
    }

    private static EventEntry FromHash(HashEntry[] hash) {
        var values = hash.ToDictionary(h => h.Name.ToString(), h => h.Value, StringComparer.Ordinal);
        string? Text(string name) => values.TryGetValue(name, out var v) && !v.IsNullOrEmpty ? v.ToString() : null;
        int? Int(string name) => Text(name) is { } s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        DateTimeOffset? Time(string name) =>
            Text(name) is { } s && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : null;
        return new EventEntry {
            Id = Text("id") ?? "",
            DeliveryId = Text("delivery_id"),
            Event = Text("event"),
            EventNumber = Int("event_number"),
            RecordType = Text("record_type") ?? "unknown",
            RecordId = Int("record_id"),
            RelatedTicketIds = (Text("related_ticket_ids") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture))
                .ToList(),
            AgentId = Int("agent_id"),
            Timestamp = Time("timestamp"),
            ReceivedAt = Time("received_at") ?? DateTimeOffset.UnixEpoch,
            Status = Text("status") switch {
                "claimed" => EventStatus.Claimed,
                "completed" => EventStatus.Completed,
                _ => EventStatus.New
            },
            ClaimedBy = Text("claimed_by"),
            ClaimedAt = Time("claimed_at"),
            CompletedBy = Text("completed_by"),
            CompletedAt = Time("completed_at"),
            Note = Text("note")
        };
    }

    // The tenant is hashed, so no tenant URL appears in key names; the {braces} keep a tenant's keys in one cluster slot.
    private sealed class TenantKeys(string tenant) {
        private readonly string _root = KeyPrefix + "{" + Hash(tenant)[..32] + "}:";

        public RedisKey All => _root + "all";
        public RedisKey Open => _root + "open";
        public RedisKey Sequence => _root + "seq";
        public string EntryPrefix => _root + "e:";
        public RedisKey Entry(string id) => EntryPrefix + id;
        public RedisKey Dedupe(string dedupeKey) => _root + "d:" + Hash(dedupeKey);

        private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
