using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Commands.Tickets;

namespace HaloPsaMcp.Modules.HaloPsa.Typed;

/// <summary>Compares the scalar fields of a ticket write with the ticket HaloPSA saved, which may drop values silently.</summary>
internal static class TicketFieldCheck {
    private static readonly HashSet<string> Unchecked = new(StringComparer.Ordinal) {
        "id", "details", "details_html", "sendack", "customfields", "attachments"
    };

    internal static IReadOnlyList<FieldMismatch> Compare(object request, JsonElement saved) {
        if (JsonSerializer.SerializeToNode(request) is not JsonObject sent || HaloPsaJson.First(saved) is not { } ticket) {
            return [];
        }
        return [.. sent
            .Where(p => !Unchecked.Contains(p.Key) && p.Value is JsonValue)
            .Select(p => (p.Key, Requested: Text(p.Value!), Actual: ticket.TryGetProperty(p.Key, out var value) ? Text(value) : null))
            .Where(f => f.Actual is not null && !Same(f.Requested, f.Actual))
            .Select(f => new FieldMismatch(f.Key, f.Requested, f.Actual))];
    }

    private static bool Same(string requested, string? actual) =>
        long.TryParse(requested, NumberStyles.Integer, CultureInfo.InvariantCulture, out var a)
            ? long.TryParse(actual, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) && a == b
            : string.Equals(requested.Trim(), actual?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonNode node) =>
        node.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString();

    private static string? Text(JsonElement element) =>
        element.ValueKind switch {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.GetRawText(),
            _ => null
        };
}

internal static class TicketStatuses {
    /// <summary>HaloPSA's built-in Cancelled (8) and Closed (9) statuses.</summary>
    internal static bool IsClosed(int? statusId) => statusId is 8 or 9;
}
