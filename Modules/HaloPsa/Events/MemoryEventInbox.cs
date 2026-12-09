namespace HaloPsaMcp.Modules.HaloPsa.Events;

/// <summary>In-process inbox for a single replica; entries are lost on restart.</summary>
internal sealed class MemoryEventInbox(EventInboxOptions options, TimeProvider clock) : IEventInbox {
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TenantInbox> _tenants = new(StringComparer.Ordinal);

    private sealed class TenantInbox {
        public List<string> Order { get; } = [];
        public Dictionary<string, EventEntry> Entries { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> Seen { get; } = new(StringComparer.Ordinal);
        public Queue<(string Key, DateTimeOffset Expires)> SeenExpiry { get; } = new();
    }

    public Task<EventAppendResult> AppendAsync(string tenant, IReadOnlyList<InboxDelivery> deliveries, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(deliveries);
        var now = clock.GetUtcNow();
        lock (_gate) {
            var inbox = Tenant(tenant);
            ForgetExpiredDeliveries(inbox, now);
            var added = 0;
            var deduped = 0;
            foreach (var delivery in deliveries) {
                if (!inbox.Seen.TryAdd(delivery.DedupeKey, now + EventInboxOptions.DedupeWindow)) {
                    deduped++;
                    continue;
                }
                inbox.SeenExpiry.Enqueue((delivery.DedupeKey, now + EventInboxOptions.DedupeWindow));
                var entry = EventEntry.From(EventIds.New(), delivery, now);
                inbox.Entries[entry.Id] = entry;
                inbox.Order.Add(entry.Id);
                added++;
            }
            return Task.FromResult(new EventAppendResult(added, deduped, Trim(inbox, now)));
        }
    }

    public Task<EventPage> ListAsync(string tenant, EventQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        var now = clock.GetUtcNow();
        var cutoff = now - options.Retention;
        lock (_gate) {
            var inbox = Tenant(tenant);
            var matches = inbox.Order
                .Select(id => inbox.Entries[id].Effective(now, options.ClaimTimeout))
                .Where(e => e.ReceivedAt >= cutoff)
                .Where(e => query.Since is not { } since || e.ReceivedAt >= since)
                .Where(e => query.RecordType is null || e.RecordType == query.RecordType)
                .Where(e => query.Statuses.Contains(e.Status))
                .Take(query.Limit + 1)
                .ToList();
            return Task.FromResult(new EventPage(matches.Take(query.Limit).ToList(), matches.Count > query.Limit));
        }
    }

    public Task<EventChangeResult> ClaimAsync(string tenant, string id, string caller, CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        lock (_gate) {
            if (Find(tenant, id, now) is not { } entry) {
                return Task.FromResult(new EventChangeResult(EventChangeOutcome.NotFound, null));
            }
            if (Refusal(entry, caller, now) is { } refused) {
                return Task.FromResult(refused);
            }
            var claimed = entry with { Status = EventStatus.Claimed, ClaimedBy = caller, ClaimedAt = now };
            Tenant(tenant).Entries[id] = claimed;
            return Task.FromResult(new EventChangeResult(EventChangeOutcome.Done, claimed));
        }
    }

    public Task<EventChangeResult> CompleteAsync(string tenant, string id, string caller, string? note, CancellationToken cancellationToken) {
        var now = clock.GetUtcNow();
        lock (_gate) {
            if (Find(tenant, id, now) is not { } entry) {
                return Task.FromResult(new EventChangeResult(EventChangeOutcome.NotFound, null));
            }
            if (Refusal(entry, caller, now) is { } refused) {
                return Task.FromResult(refused);
            }
            var completed = entry with {
                Status = EventStatus.Completed, CompletedBy = caller, CompletedAt = now, Note = note ?? entry.Note
            };
            Tenant(tenant).Entries[id] = completed;
            return Task.FromResult(new EventChangeResult(EventChangeOutcome.Done, completed));
        }
    }

    private EventChangeResult? Refusal(EventEntry entry, string caller, DateTimeOffset now) {
        if (entry.Status == EventStatus.Completed) {
            return new(EventChangeOutcome.AlreadyCompleted, entry);
        }
        var heldByOther = entry.Status == EventStatus.Claimed && entry.ClaimedBy != caller;
        return heldByOther && !entry.ClaimExpired(now, options.ClaimTimeout) ? new(EventChangeOutcome.ClaimedByOther, entry) : null;
    }

    private EventEntry? Find(string tenant, string id, DateTimeOffset now) =>
        Tenant(tenant).Entries.TryGetValue(id, out var entry) && entry.ReceivedAt >= now - options.Retention ? entry : null;

    private TenantInbox Tenant(string tenant) {
        if (!_tenants.TryGetValue(tenant, out var inbox)) {
            inbox = new TenantInbox();
            _tenants[tenant] = inbox;
        }
        return inbox;
    }

    private static void ForgetExpiredDeliveries(TenantInbox inbox, DateTimeOffset now) {
        while (inbox.SeenExpiry.TryPeek(out var head) && head.Expires <= now) {
            inbox.SeenExpiry.Dequeue();
            inbox.Seen.Remove(head.Key);
        }
    }

    private int Trim(TenantInbox inbox, DateTimeOffset now) {
        var cutoff = now - options.Retention;
        var expired = inbox.Order.TakeWhile(id => inbox.Entries[id].ReceivedAt < cutoff).Count();
        var trim = Math.Max(expired, inbox.Order.Count - options.MaxEntries);
        if (trim <= 0) {
            return 0;
        }
        foreach (var id in inbox.Order.Take(trim)) {
            inbox.Entries.Remove(id);
        }
        inbox.Order.RemoveRange(0, trim);
        return trim;
    }
}
