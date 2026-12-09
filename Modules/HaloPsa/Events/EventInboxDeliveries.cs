using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Events;

/// <summary>Reduces webhook deliveries to inbox ids. Content, message and every other field are dropped.</summary>
internal static class EventInboxDeliveries {
    private const int MaxEventNameLength = 60;
    private const int MaxDeliveryIdLength = 64;
    private const int MaxRelatedTickets = 50;

    private static readonly Dictionary<string, (int Number, string Name)> KnownEvents =
        CacheWebhookSetup.Events.ToDictionary(e => Normalize(e.Name), e => e, StringComparer.Ordinal);

    internal static List<InboxDelivery> Parse(byte[] body) {
        try {
            using var doc = JsonDocument.Parse(body);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : [doc.RootElement];
            return items.Where(i => i.ValueKind == JsonValueKind.Object).Select(Read).ToList();
        } catch (JsonException) {
            return [];
        }
    }

    internal static string RecordTypeName(WebhookRecordType type) => type switch {
        WebhookRecordType.Ticket => "ticket",
        WebhookRecordType.Client => "client",
        WebhookRecordType.Site => "site",
        WebhookRecordType.User => "user",
        WebhookRecordType.Asset => "asset",
        WebhookRecordType.TicketType => "ticket_type",
        _ => "unknown"
    };

    internal static readonly string[] RecordTypes = ["ticket", "client", "site", "user", "asset", "ticket_type", "unknown"];

    private static InboxDelivery Read(JsonElement item) {
        var record = HaloPsaWebhookEvents.Read(item);
        var objectId = item.TryGetProperty("object_id", out var obj) ? HaloPsaWebhookEvents.PositiveInt(obj) : null;
        var recordId = record.Id ?? (record.Type is WebhookRecordType.Site or WebhookRecordType.User or WebhookRecordType.TicketType ? objectId : null);
        var deliveryId = DeliveryId(item);
        var (eventNumber, eventName) = EventName(item);
        return new InboxDelivery(
            deliveryId is null ? "body:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(item.GetRawText()))) : "id:" + deliveryId,
            deliveryId,
            eventName,
            eventNumber,
            RecordTypeName(record.Type),
            recordId,
            record.Type == WebhookRecordType.Ticket ? [] : RelatedTickets(item),
            item.TryGetProperty("agent_id", out var agent) ? HaloPsaWebhookEvents.PositiveInt(agent) : null,
            Timestamp(item));
    }

    // Client events carry the client's tickets as content.ticket_id: [].
    private static List<int> RelatedTickets(JsonElement item) {
        if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty("ticket_id", out var ids)) {
            return [];
        }
        var values = ids.ValueKind == JsonValueKind.Array ? ids.EnumerateArray().ToList() : [ids];
        return values.Select(HaloPsaWebhookEvents.PositiveInt).OfType<int>().Distinct().Take(MaxRelatedTickets).ToList();
    }

    private static string? DeliveryId(JsonElement item) {
        if (!item.TryGetProperty("id", out var id)) {
            return null;
        }
        var value = id.ValueKind switch {
            JsonValueKind.String => id.GetString(),
            JsonValueKind.Number => id.GetRawText(),
            _ => null
        };
        return value is { Length: > 0 and <= MaxDeliveryIdLength } && value.All(IsDeliveryIdChar) ? value : null;
    }

    private static bool IsDeliveryIdChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    private static (int? Number, string? Name) EventName(JsonElement item) {
        if (!item.TryGetProperty("event", out var evt) || evt.ValueKind != JsonValueKind.String ||
            Normalize(evt.GetString() ?? "") is not { Length: > 0 } normalized) {
            return (null, null);
        }
        if (KnownEvents.TryGetValue(normalized, out var known)) {
            return (known.Number, known.Name);
        }
        return (null, normalized.Length > MaxEventNameLength ? normalized[..MaxEventNameLength].TrimEnd() : normalized);
    }

    private static string Normalize(string name) {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.ToLowerInvariant()) {
            if (char.IsAsciiLetterOrDigit(c)) {
                sb.Append(c);
            } else if (sb.Length > 0 && sb[^1] != ' ') {
                sb.Append(' ');
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static DateTimeOffset? Timestamp(JsonElement item) =>
        item.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;
}
