using System.Globalization;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;

namespace HaloPsaMcp.Modules.HaloPsa.Endpoints;

internal enum WebhookRecordType {
    Unknown,
    TicketType,
    Ticket,
    Client,
    Site,
    User,
    Asset
}

internal readonly record struct WebhookRecord(WebhookRecordType Type, int? Id) {
    /// <summary>The cache tags this change evicts, or null when it needs tenant-wide eviction.</summary>
    internal IReadOnlyList<string>? Tags => (Type, Id) switch {
        (WebhookRecordType.Ticket, { } id) => [HaloPsaCacheTags.Ticket(id), HaloPsaCacheTags.Tickets],
        (WebhookRecordType.Client, { } id) => [HaloPsaCacheTags.Client(id), HaloPsaCacheTags.Clients],
        (WebhookRecordType.Asset, { } id) => [HaloPsaCacheTags.Asset(id), HaloPsaCacheTags.Assets],
        (WebhookRecordType.Site, _) => [HaloPsaCacheTags.Resource(HaloPsaCacheTags.SiteArea)],
        (WebhookRecordType.User, _) => [HaloPsaCacheTags.Resource(HaloPsaCacheTags.UsersArea)],
        (WebhookRecordType.TicketType, _) => [HaloPsaCacheTags.Resource(HaloPsaCacheTags.TicketTypeArea)],
        _ => null
    };

    public override string ToString() =>
        Type.ToString().ToLowerInvariant() + (Id is { } id ? ":" + id.ToString(CultureInfo.InvariantCulture) : "");
}

/// <summary>
/// Reads which record a HaloPSA webhook delivery is about. HaloPSA names the event with the tenant's own
/// terminology (a ticket may be a "request", a client a "customer"), lowercased.
/// </summary>
internal static class HaloPsaWebhookEvents {
    private static readonly string[] TicketIdKeys = ["ticket_id", "faultid", "Faultid"];

    private static readonly (WebhookRecordType Type, string[] Phrases)[] Rules = [
        (WebhookRecordType.TicketType, ["ticket type", "request type"]),
        (WebhookRecordType.Ticket, ["ticket", "request", "closed", "action added", "logged", "status changed"]),
        (WebhookRecordType.Client, ["client", "customer"]),
        (WebhookRecordType.Site, ["site"]),
        (WebhookRecordType.User, ["user", "end user", "contact"]),
        (WebhookRecordType.Asset, ["asset", "device", "configuration item"])
    ];

    internal static List<WebhookRecord> Parse(byte[] body) {
        try {
            using var doc = JsonDocument.Parse(body);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : [doc.RootElement];
            return items.Where(i => i.ValueKind == JsonValueKind.Object).Select(Read).Distinct().ToList();
        } catch (JsonException) {
            return [];
        }
    }

    internal static WebhookRecordType Classify(string? eventName) {
        if (string.IsNullOrWhiteSpace(eventName)) {
            return WebhookRecordType.Unknown;
        }
        var subject = " " + Subject(eventName) + " ";
        foreach (var (type, phrases) in Rules) {
            if (phrases.Any(p => subject.Contains(" " + p + " ", StringComparison.Ordinal))) {
                return type;
            }
        }
        return WebhookRecordType.Unknown;
    }

    // The record noun, without the actor ("ticket updated by user" is a ticket event) or the " - All" suffix.
    private static string Subject(string eventName) {
        var lower = eventName.ToLowerInvariant();
        var suffix = lower.IndexOf(" - ", StringComparison.Ordinal);
        if (suffix >= 0) {
            lower = lower[..suffix];
        }
        var sb = new StringBuilder(lower.Length);
        foreach (var c in lower) {
            if (char.IsLetterOrDigit(c)) {
                sb.Append(c);
            } else if (sb.Length > 0 && sb[^1] != ' ') {
                sb.Append(' ');
            }
        }
        var normalized = sb.ToString().TrimEnd();
        var actor = normalized.IndexOf(" by ", StringComparison.Ordinal);
        return actor >= 0 ? normalized[..actor] : normalized;
    }

    internal static WebhookRecord Read(JsonElement item) {
        var eventName = item.TryGetProperty("event", out var evt) && evt.ValueKind == JsonValueKind.String ? evt.GetString() : null;
        var type = Classify(eventName);
        var ticketId = TicketId(item);
        if (type == WebhookRecordType.Unknown && ticketId is not null) {
            type = WebhookRecordType.Ticket;
        }
        var objectId = item.TryGetProperty("object_id", out var obj) ? PositiveInt(obj) : null;
        return type switch {
            // An action event's object_id may be the action's id rather than the ticket's.
            WebhookRecordType.Ticket => new(type, ticketId ?? (eventName?.Contains("action", StringComparison.OrdinalIgnoreCase) == true ? null : objectId)),
            WebhookRecordType.Client or WebhookRecordType.Asset => new(type, objectId),
            _ => new(type, null)
        };
    }

    // HaloPSA puts custom-payload fields under "content" and the record id in "object_id".
    private static int? TicketId(JsonElement item) =>
        (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Object ? DirectTicketId(content) : null)
        ?? DirectTicketId(item);

    private static int? DirectTicketId(JsonElement item) {
        foreach (var name in TicketIdKeys) {
            if (item.TryGetProperty(name, out var value)) {
                return PositiveInt(value);
            }
        }
        return null;
    }

    internal static int? PositiveInt(JsonElement value) => value.ValueKind switch {
        JsonValueKind.Number when value.TryGetInt32(out var n) && n > 0 => n,
        JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s > 0 => s,
        _ => null
    };
}
