using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Typed;

internal sealed record PagedRows(IReadOnlyList<JsonElement> Rows, bool MoreAvailable, int? RecordCount, int Pages, int DroppedByRecheck = 0) {
    /// <summary>Drops rows that fail <paramref name="keep"/>, for filters HaloPSA may silently ignore.</summary>
    internal PagedRows Recheck(Func<JsonElement, bool> keep) {
        var kept = Rows.Where(keep).ToList();
        return this with { Rows = kept, DroppedByRecheck = DroppedByRecheck + Rows.Count - kept.Count };
    }

    /// <summary>Keeps rows whose <paramref name="field"/> equals <paramref name="expected"/>, and rows that don't carry it.</summary>
    internal PagedRows RecheckField(string field, int? expected) =>
        expected is not { } value ? this : Recheck(row => HaloPsaJson.Int(row, field) is not { } actual || actual == value);
}

internal static class HaloPsaPaging {
    internal const int MaxLimit = 500;

    /// <summary>
    /// Reads up to <paramref name="limit"/> rows with pageinate paging, a page of at most
    /// <see cref="ApiRawAccess.MaxPageSize"/> at a time, stopping at the first page that isn't full.
    /// </summary>
    internal static async Task<PagedRows> FetchAsync(
        HaloPsaClient client, HaloPsaCacheTier tier, string endpoint, IReadOnlyDictionary<string, string> query,
        int limit, IReadOnlyCollection<string> tags, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(query);
        limit = Math.Clamp(limit, 1, MaxLimit);
        var pageSize = Math.Min(limit, ApiRawAccess.MaxPageSize);
        var rows = new List<JsonElement>();
        int? recordCount = null;
        for (var page = 1; ; page++) {
            var parameters = new Dictionary<string, string>(query, StringComparer.Ordinal) {
                ["pageinate"] = "true",
                ["page_no"] = page.ToString(CultureInfo.InvariantCulture),
                ["page_size"] = pageSize.ToString(CultureInfo.InvariantCulture)
            };
            var data = await client.GetCachedAsync<JsonElement>(tier, endpoint, parameters, tags, cancellationToken).ConfigureAwait(false);
            recordCount ??= HaloPsaJson.Int(data, "record_count");
            var pageRows = HaloPsaJson.Rows(data);
            var room = limit - rows.Count;
            rows.AddRange(pageRows.Take(room));
            // A page larger than asked for means HaloPSA ignored the paging and sent everything.
            if (pageRows.Count != pageSize) {
                return new PagedRows(rows, pageRows.Count > room, recordCount, page);
            }
            if (rows.Count >= limit) {
                return new PagedRows(rows, recordCount is not { } total || total > rows.Count, recordCount, page);
            }
        }
    }
}

internal static class HaloPsaJson {
    private static readonly string[] CollectionKeys = [
        "tickets", "actions", "users", "clients", "sites", "assets", "attachments", "invoices", "quotes", "items",
        "agents", "appointments", "articles", "contracts", "reports", "suppliers", "purchaseorders", "salesorders", "records", "data", "results", "value"
    ];

    internal static IReadOnlyList<JsonElement> Rows(JsonElement data) {
        if (data.ValueKind == JsonValueKind.Array) {
            return [.. data.EnumerateArray()];
        }
        if (data.ValueKind != JsonValueKind.Object) {
            return [];
        }
        var keyed = CollectionKeys
            .Select(key => data.TryGetProperty(key, out var rows) ? rows : default)
            .FirstOrDefault(rows => rows.ValueKind == JsonValueKind.Array);
        if (keyed.ValueKind == JsonValueKind.Array) {
            return [.. keyed.EnumerateArray()];
        }
        var arrays = data.EnumerateObject().Select(p => p.Value).Where(v => v.ValueKind == JsonValueKind.Array).ToList();
        return arrays.Count == 1 ? [.. arrays[0].EnumerateArray()] : [];
    }

    /// <summary>The first object of a write response, which HaloPSA returns as an object or a one-element array.</summary>
    internal static JsonElement? First(JsonElement data) =>
        data.ValueKind switch {
            JsonValueKind.Array when data.GetArrayLength() > 0 => data[0],
            JsonValueKind.Object => data,
            _ => null
        };

    internal static int? Int(JsonElement element, string property) {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) {
            return null;
        }
        return value.ValueKind switch {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    internal static string? String(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    internal static bool? Bool(JsonElement element, string property) {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) {
            return null;
        }
        return value.ValueKind switch {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out var n) => n != 0,
            _ => null
        };
    }
}
