using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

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
    private const int MaxStringChars = 2_000;

    private static readonly JsonSerializerOptions Indented = new() {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string Render(JsonObject envelope, string dataKey, int maxChars = MaxChars) {
        ArgumentNullException.ThrowIfNull(envelope);
        var text = envelope.ToJsonString(Indented);
        if (text.Length <= maxChars) {
            return text;
        }

        if (Records(envelope[dataKey]) is { Count: > 1 } records) {
            var total = records.Count;
            while (text.Length > maxChars && records.Count > 1) {
                var keep = Math.Max(1, (int)(records.Count * ((double)maxChars / text.Length) * 0.9));
                while (records.Count > keep) {
                    records.RemoveAt(records.Count - 1);
                }
                envelope["truncated"] = string.Create(CultureInfo.InvariantCulture,
                    $"Showing {records.Count} of {total} records to stay under {maxChars} characters. Ask for a smaller page or narrower filters.");
                text = envelope.ToJsonString(Indented);
            }
            if (text.Length <= maxChars) {
                return text;
            }
        }

        if (TrimStrings(envelope[dataKey]) > 0) {
            envelope["truncated"] = $"Long text values were cut to {MaxStringChars} characters. {envelope["truncated"]?.GetValue<string>()}".Trim();
            text = envelope.ToJsonString(Indented);
            if (text.Length <= maxChars) {
                return text;
            }
        }

        var data = envelope[dataKey]?.ToJsonString() ?? "";
        envelope[dataKey] = data[..Math.Min(data.Length, maxChars / 2)];
        envelope["truncated"] = string.Create(CultureInfo.InvariantCulture,
            $"The response was {data.Length} characters, too large to show whole; data holds the start of it as text. Narrow the request.");
        return envelope.ToJsonString(Indented);
    }

    /// <summary>Trims any tool text to <paramref name="maxChars"/>: a JSON object by records like <see cref="Render"/>, other text by cutting it with a note.</summary>
    internal static string LimitText(string text, int maxChars = MaxChars) {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= maxChars) {
            return text;
        }
        if (ParseObject(text) is { Count: > 0 } envelope) {
            var dataKey = envelope.MaxBy(p => p.Value?.ToJsonString().Length ?? 0).Key;
            var rendered = Render(envelope, dataKey, maxChars);
            if (rendered.Length <= maxChars) {
                return rendered;
            }
        }
        var note = string.Create(CultureInfo.InvariantCulture,
            $"\n\n[truncated: the result was {text.Length} characters, more than the {maxChars} a tool result may hold. Narrow the request.]");
        var keep = Math.Max(0, maxChars - note.Length);
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1])) {
            keep--;
        }
        return text[..keep] + note;
    }

    private static JsonObject? ParseObject(string text) {
        if (!text.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal)) {
            return null;
        }
        try {
            return JsonNode.Parse(text) as JsonObject;
        } catch (JsonException) {
            return null;
        }
    }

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
