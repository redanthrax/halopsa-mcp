using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HaloPsaMcp.Modules.HaloPsa.RawApi;

/// <summary>Masks values of secret-like properties at any depth.</summary>
internal static class ApiRedactor {
    internal const string Mask = "[redacted]";

    private static readonly string[] SecretWords = [
        "password", "passwd", "passphrase", "secret", "token", "apikey", "privatekey", "connectionstring",
        "credential", "accesskey", "signingkey", "encryptionkey", "sharedkey"
    ];

    internal static bool IsSecretName(string name) {
        var compact = new string([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
        return SecretWords.Any(w => compact.Contains(w, StringComparison.Ordinal));
    }

    private static readonly string[] SecretMetadataSuffixes = [
        "expiry", "expirydate", "expire", "expired", "expirydays", "expirymins", "dategenerated", "lastusedate", "used", "type", "method"
    ];

    /// <summary>Like <see cref="IsSecretName"/>, but allows columns that only describe a secret, such as its expiry.</summary>
    internal static bool IsSecretColumn(string name) =>
        IsSecretName(name) && !SecretMetadataSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    /// <summary>Copies query rows with text in secret-like columns masked.</summary>
    internal static List<Dictionary<string, object>> RedactRows(IEnumerable<Dictionary<string, object>> rows) =>
        [.. rows.Select(row => row.ToDictionary(p => p.Key, p => IsSecretColumn(p.Key) && IsText(p.Value) ? Mask : p.Value))];

    private static bool IsText(object? value) =>
        value is string { Length: > 0 } or JsonElement { ValueKind: JsonValueKind.String };

    /// <summary>Masks in place and returns how many values were masked. Nulls, booleans and empty strings are kept.</summary>
    internal static int Redact(JsonNode? node) {
        switch (node) {
            case JsonObject obj:
                var count = 0;
                foreach (var (key, value) in obj.ToList()) {
                    if (IsSecretName(key) && HasSecret(value)) {
                        obj[key] = Mask;
                        count++;
                    } else {
                        count += Redact(value);
                    }
                }
                return count;
            case JsonArray array:
                return array.Sum(Redact);
            default:
                return 0;
        }
    }

    private static bool HasSecret(JsonNode? value) =>
        value is not null && value.GetValueKind() switch {
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => false,
            JsonValueKind.String => value.GetValue<string>().Length > 0,
            _ => true
        };
}

/// <summary>Renders tool output and trims it to stay under a character budget.</summary>
internal static class ApiOutputLimiter {
    internal const int MaxChars = 150_000;
    internal const int NoticeReserve = 1_000;
    internal const int RenderChars = MaxChars - NoticeReserve;
    private const int MaxStringChars = 2_000;
    private const int MaxJsonStarts = 8;
    private const int MinJsonChars = 200;

    private static readonly System.Text.Encodings.Web.JavaScriptEncoder RelaxedEncoder =
        System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = RelaxedEncoder };

    private static readonly JsonSerializerOptions Compact = new() { Encoder = RelaxedEncoder };

    private static readonly Regex ShownOfTotal = new(
        @"Showing \d+ of (?<total>\d+) records", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static string Render(JsonObject envelope, string dataKey, int? maxChars = null) =>
        RenderAs(envelope, dataKey, maxChars ?? RenderChars, maxChars ?? MaxChars, Indented);

    private static string RenderAs(JsonObject envelope, string dataKey, int maxChars, int limit, JsonSerializerOptions format) {
        ArgumentNullException.ThrowIfNull(envelope);
        var text = envelope.ToJsonString(format);
        if (text.Length <= maxChars) {
            return text;
        }

        if (Records(envelope[dataKey]) is { Count: > 1 } records) {
            var total = PriorTotal(envelope["truncated"]) ?? records.Count;
            while (text.Length > maxChars && records.Count > 1) {
                RemoveTail(records, Keep(records.Count, text.Length, maxChars));
                envelope["truncated"] = string.Create(CultureInfo.InvariantCulture,
                    $"Showing {records.Count} of {total} records to stay under {limit} characters. Ask for a smaller page or narrower filters.");
                text = envelope.ToJsonString(format);
            }
            if (text.Length <= maxChars) {
                return text;
            }
        }

        if (TrimStrings(envelope[dataKey]) > 0) {
            envelope["truncated"] = $"Long text values were cut to {MaxStringChars} characters. {envelope["truncated"]?.GetValue<string>()}".Trim();
            text = envelope.ToJsonString(format);
            if (text.Length <= maxChars) {
                return text;
            }
        }

        var data = envelope[dataKey]?.ToJsonString() ?? "";
        envelope[dataKey] = data[..Math.Min(data.Length, maxChars / 2)];
        envelope["truncated"] = string.Create(CultureInfo.InvariantCulture,
            $"The response was {data.Length} characters, too large to show whole; data holds the start of it as text. Narrow the request.");
        return envelope.ToJsonString(format);
    }

    /// <summary>Trims any tool text to <paramref name="maxChars"/>: a JSON object by records like <see cref="Render"/>, other text by cutting it with a note.</summary>
    internal static string LimitText(string text, int maxChars = MaxChars) {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= maxChars) {
            return text;
        }
        if (FindJson(text) is { } part && maxChars - part.Prefix.Length - part.Suffix.Length is var budget and >= MinJsonChars) {
            var format = part.Json.Contains('\n', StringComparison.Ordinal) ? Indented : Compact;
            var json = part.Node switch {
                JsonObject envelope => LimitObject(envelope, budget, maxChars, format),
                JsonArray items => LimitArray(items, budget, maxChars, format),
                _ => null
            };
            if (json is not null && json.Length <= budget) {
                return part.Prefix + json + part.Suffix;
            }
        }
        return Cut(text, maxChars);
    }

    private static string? LimitObject(JsonObject envelope, int budget, int limit, JsonSerializerOptions format) {
        if (envelope.Count == 0) {
            return null;
        }
        var dataKey = envelope.MaxBy(p => p.Value?.ToJsonString().Length ?? 0).Key;
        return RenderAs(envelope, dataKey, budget, limit, format);
    }

    private static string? LimitArray(JsonArray items, int budget, int limit, JsonSerializerOptions format) {
        var total = items.Count;
        string Note(string extra) => string.Create(CultureInfo.InvariantCulture,
            $"\n\n[truncated: showing {items.Count} of {total} items to stay under {limit} characters.{extra} Ask for fewer rows or narrower filters.]");
        var text = items.ToJsonString(format);
        while (items.Count > 1 && text.Length + Note("").Length > budget) {
            RemoveTail(items, Keep(items.Count, text.Length + Note("").Length, budget));
            text = items.ToJsonString(format);
        }
        if (text.Length + Note("").Length <= budget) {
            return text + Note("");
        }
        if (TrimStrings(items) > 0) {
            var note = Note(string.Create(CultureInfo.InvariantCulture, $" Long text values were cut to {MaxStringChars} characters."));
            text = items.ToJsonString(format);
            if (text.Length + note.Length <= budget) {
                return text + note;
            }
        }
        return null;
    }

    private static string Cut(string text, int maxChars) {
        var note = string.Create(CultureInfo.InvariantCulture,
            $"\n\n[truncated: the result was {text.Length} characters, more than the {maxChars} a tool result may hold. Narrow the request.]");
        if (note.Length >= maxChars) {
            note = "";
        }
        var keep = maxChars - note.Length;
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1])) {
            keep--;
        }
        return text[..keep] + note;
    }

    private sealed record JsonPart(string Prefix, string Json, JsonNode Node, string Suffix);

    private static JsonPart? FindJson(string text) =>
        JsonStarts(text).Take(MaxJsonStarts).Select(start => ReadJson(text, start)).FirstOrDefault(part => part is not null);

    private static IEnumerable<int> JsonStarts(string text) {
        var first = text.Length - text.AsSpan().TrimStart().Length;
        if (first < text.Length && text[first] is '{' or '[') {
            yield return first;
        }
        for (var i = text.IndexOf('\n', first); i >= 0 && i + 1 < text.Length; i = text.IndexOf('\n', i + 1)) {
            if (text[i + 1] is '{' or '[') {
                yield return i + 1;
            }
        }
    }

    private static JsonPart? ReadJson(string text, int start) {
        var bytes = Encoding.UTF8.GetBytes(text[start..]);
        try {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowMultipleValues = true });
            if (!reader.Read() || reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray)) {
                return null;
            }
            reader.Skip();
            var length = (int)reader.BytesConsumed;
            var end = start + Encoding.UTF8.GetCharCount(bytes, 0, length);
            var node = JsonNode.Parse(bytes.AsSpan(0, length));
            return node is null ? null : new JsonPart(text[..start], text[start..end], node, text[end..]);
        } catch (JsonException) {
            return null;
        }
    }

    private static int Keep(int count, int length, int maxChars) =>
        Math.Max(1, (int)(count * ((double)maxChars / length) * 0.9));

    private static void RemoveTail(JsonArray items, int keep) {
        while (items.Count > keep) {
            items.RemoveAt(items.Count - 1);
        }
    }

    private static int? PriorTotal(JsonNode? note) =>
        note is JsonValue value && value.GetValueKind() == JsonValueKind.String
            && ShownOfTotal.Match(value.GetValue<string>()) is { Success: true } match
            && int.TryParse(match.Groups["total"].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)
            ? total
            : null;

    private static JsonArray? Records(JsonNode? data) =>
        data switch {
            JsonArray array => array,
            JsonObject obj => obj.Select(p => p.Value).OfType<JsonArray>().OrderByDescending(a => a.Count).FirstOrDefault(),
            _ => null
        };

    private static int TrimStrings(JsonNode? node) {
        switch (node) {
            case JsonObject obj:
                var trimmed = 0;
                foreach (var (key, value) in obj.ToList()) {
                    if (LongString(value) is { } text) {
                        obj[key] = text[..MaxStringChars] + "… [cut]";
                        trimmed++;
                    } else {
                        trimmed += TrimStrings(value);
                    }
                }
                return trimmed;
            case JsonArray array:
                var count = 0;
                for (var i = 0; i < array.Count; i++) {
                    if (LongString(array[i]) is { } text) {
                        array[i] = text[..MaxStringChars] + "… [cut]";
                        count++;
                    } else {
                        count += TrimStrings(array[i]);
                    }
                }
                return count;
            default:
                return 0;
        }
    }

    private static string? LongString(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.GetValue<string>() is { Length: > MaxStringChars } text
            ? text
            : null;
}
