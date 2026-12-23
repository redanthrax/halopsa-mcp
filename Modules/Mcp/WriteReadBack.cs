using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>
/// Re-reads a saved record, bypassing the read cache, and lists the sent fields that HaloPSA didn't keep.
/// A failed read-back is reported, never thrown: the write itself already happened.
/// </summary>
internal sealed record WriteReadBack(int Checked, IReadOnlyList<JsonObject> NotApplied, IReadOnlyList<string> NotReported, string? Error = null) {
    private const string LinesField = "lines";
    private const string CreateOnlyPrefix = "newclient_";

    internal bool HasMismatch => NotApplied.Count > 0;

    internal JsonObject ToJson() {
        var result = new JsonObject { ["checked"] = Checked, ["not_applied"] = new JsonArray([.. NotApplied]) };
        if (NotReported.Count > 0) {
            result["not_reported"] = new JsonArray([.. NotReported.Select(n => (JsonNode)n)]);
        }
        if (HasMismatch) {
            result["message"] = "HaloPSA accepted the write but these fields don't have the values sent.";
        }
        if (Error is not null) {
            result["error"] = Error;
        }
        return result;
    }

    internal static async Task<WriteReadBack> CheckAsync(
        HaloPsaClient client, string endpoint, int? id, Dictionary<string, object> sent, CancellationToken cancellationToken) {
        if (id is not { } recordId) {
            return Failed("HaloPSA returned no record id, so the write couldn't be read back");
        }
        try {
            var data = await client.GetAsync<JsonElement>(
                $"{endpoint}/{recordId.ToString(CultureInfo.InvariantCulture)}",
                new Dictionary<string, string> { ["includedetails"] = "true" }, cancellationToken).ConfigureAwait(false);
            return Compare(JsonSerializer.SerializeToElement(sent), HaloPsaJson.First(data) ?? data);
        } catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)) {
            return Failed("read-back failed: " + (ex is HaloPsaApiException ? ex.Message : ex.GetType().Name));
        }
    }

    internal static WriteReadBack Compare(JsonElement sent, JsonElement actual) {
        var notApplied = new List<JsonObject>();
        var notReported = new List<string>();
        var checkedCount = 0;
        foreach (var (path, expected, found) in Pairs("", sent, actual)) {
            if (found is not { } value) {
                notReported.Add(path);
                continue;
            }
            checkedCount++;
            if (!Same(expected, value)) {
                notApplied.Add(new JsonObject {
                    ["field"] = path,
                    ["sent"] = JsonNode.Parse(expected.GetRawText()),
                    ["actual"] = JsonNode.Parse(value.GetRawText())
                });
            }
        }
        return new WriteReadBack(checkedCount, notApplied, notReported);
    }

    private static IEnumerable<(string Path, JsonElement Expected, JsonElement? Actual)> Pairs(string prefix, JsonElement sent, JsonElement actual) =>
        sent.EnumerateObject()
            .Where(p => !p.Name.StartsWith(CreateOnlyPrefix, StringComparison.Ordinal)
                && p.Value.ValueKind != JsonValueKind.Null
                && (p.Value.ValueKind != JsonValueKind.Array || p.Name == LinesField))
            .SelectMany(p => {
                JsonElement? found = actual.ValueKind == JsonValueKind.Object && actual.TryGetProperty(p.Name, out var v) ? v : null;
                if (p.Value.ValueKind == JsonValueKind.Array) {
                    return LinePairs(prefix + p.Name, p.Value, found);
                }
                return p.Value.ValueKind == JsonValueKind.Object && found is { ValueKind: JsonValueKind.Object } nested
                    ? Pairs(prefix + p.Name + ".", p.Value, nested)
                    : [(prefix + p.Name, p.Value, found)];
            });

    private static IEnumerable<(string Path, JsonElement Expected, JsonElement? Actual)> LinePairs(string path, JsonElement sent, JsonElement? actual) {
        if (actual is not { ValueKind: JsonValueKind.Array } saved) {
            return [(path, sent, null)];
        }
        var count = (path + ".count", JsonSerializer.SerializeToElement(sent.GetArrayLength()), (JsonElement?)JsonSerializer.SerializeToElement(saved.GetArrayLength()));
        return sent.EnumerateArray().Zip(saved.EnumerateArray())
            .SelectMany((line, i) => Pairs($"{path}[{i}].", line.First, line.Second))
            .Prepend(count);
    }

    private static bool Same(JsonElement expected, JsonElement actual) {
        if (Number(expected) is { } a && Number(actual) is { } b) {
            return a == b;
        }
        var left = expected.ToString();
        var right = actual.ToString();
        if (Date(left) is { } from && Date(right) is { } to) {
            return Math.Abs((from - to).TotalSeconds) < 1;
        }
        return string.Equals(Normalize(left), Normalize(right), StringComparison.Ordinal);
    }

    private static decimal? Number(JsonElement value) => value.ValueKind switch {
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
        JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null
    };

    private static DateTimeOffset? Date(string value) =>
        value.Length >= 19 && value[4] == '-' && value[10] == 'T'
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;

    // HaloPSA may wrap plain text in HTML or change its line endings when it saves it.
    private static string Normalize(string value) =>
        string.Join(' ', WebUtility.HtmlDecode(ListExcerpt.StripTags(value)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static WriteReadBack Failed(string error) => new(0, [], [], error);
}
