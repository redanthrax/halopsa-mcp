using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.RawApi;

/// <summary>Checks a request body against the catalog: HaloPSA silently drops unknown fields, so we refuse them.</summary>
internal static class ApiBodyValidator {
    private const int MaxReportedProblems = 10;
    private const int MaxSuggestions = 3;

    internal static JsonNode? Validate(ApiOperation op, ApiCatalogData data, JsonNode? body) {
        ArgumentNullException.ThrowIfNull(op);
        ArgumentNullException.ThrowIfNull(data);
        if (op.Method == "DELETE") {
            return body is null ? null : throw new ToolInputException("DELETE takes no body");
        }
        if (body is null) {
            return op.Body.Kind is ApiBodyKind.Object or ApiBodyKind.ArrayOfObject
                ? throw new ToolInputException($"{op.Id} needs a body; see halopsa_api_describe for its fields")
                : null;
        }

        List<JsonObject>? items = op.Body.Kind switch {
            ApiBodyKind.None => throw new ToolInputException($"{op.Id} takes no request body"),
            ApiBodyKind.Other => null,
            ApiBodyKind.Object => body is JsonObject single
                ? [single]
                : throw new ToolInputException($"{op.Id} expects a single JSON object as its body"),
            _ => ArrayItems(op, ref body)
        };

        if (items is not null && op.Body.Schema is { } schemaName && data.Schemas.TryGetValue(schemaName, out var schema)) {
            CheckProperties(items, schema);
        }
        ApiEndpointGuard.CheckSql(body);
        return body;
    }

    private static List<JsonObject> ArrayItems(ApiOperation op, ref JsonNode? body) {
        if (body is JsonObject single) {
            body = new JsonArray(single);
            return [single];
        }
        if (body is not JsonArray array) {
            throw new ToolInputException($"{op.Id} expects an array of objects (a single object is wrapped for you)");
        }
        if (array.Count == 0) {
            throw new ToolInputException("body array is empty");
        }
        var notObject = array.Select((item, i) => (Item: item, Index: i)).Where(x => x.Item is not JsonObject).Select(x => (int?)x.Index).FirstOrDefault();
        if (notObject is { } index) {
            throw new ToolInputException($"every item in the body array must be an object (item {index} isn't)");
        }
        return [.. array.Cast<JsonObject>()];
    }

    private static void CheckProperties(List<JsonObject> items, ApiSchemaFields schema) {
        var fields = schema.Fields
            .Where(f => !f.Name.Contains('.', StringComparison.Ordinal))
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Type, StringComparer.OrdinalIgnoreCase);
        if (fields.Count == 0) {
            return;
        }
        var problems = items
            .SelectMany((item, index) => item.Select(p => Problem(fields, p.Key, p.Value))
                .OfType<string>()
                .Select(problem => items.Count > 1 ? $"item {index}: {problem}" : problem))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (problems.Count > 0) {
            var shown = string.Join("; ", problems.Take(MaxReportedProblems));
            var more = problems.Count > MaxReportedProblems ? $" (and {problems.Count - MaxReportedProblems} more)" : "";
            throw new ToolInputException($"body doesn't match {schema.Name}: {shown}{more}. See halopsa_api_describe with fields=<name> for the schema");
        }
    }

    private static string? Problem(Dictionary<string, string> fields, string name, JsonNode? value) {
        if (!fields.TryGetValue(name, out var type)) {
            var suggestions = Suggest(name, fields.Keys);
            return suggestions.Count == 0
                ? $"unknown property '{name}'"
                : $"unknown property '{name}' (did you mean {string.Join(", ", suggestions.Select(s => "'" + s + "'"))}?)";
        }
        return TypeProblem(name, type, value);
    }

    internal static List<string> Suggest(string name, IEnumerable<string> candidates) {
        var lower = name.ToLowerInvariant();
        var limit = lower.Length >= 5 ? 2 : 1;
        return [.. candidates
            .Select(c => (Name: c, Distance: Distance(lower, c.ToLowerInvariant())))
            .Where(c => c.Distance <= limit || IsPrefixPair(lower, c.Name.ToLowerInvariant()))
            .OrderBy(c => c.Distance)
            .ThenBy(c => c.Name.Length)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxSuggestions)
            .Select(c => c.Name)];
    }

    private static bool IsPrefixPair(string a, string b) =>
        Math.Min(a.Length, b.Length) >= 3 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));

    private static int Distance(string a, string b) {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) {
            previous[j] = j;
        }
        for (var i = 1; i <= a.Length; i++) {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++) {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    private static string? TypeProblem(string name, string type, JsonNode? value) {
        if (value is null) {
            return null;
        }
        var kind = value.GetValueKind();
        var expected = type.Split('<', '(')[0];
        var ok = expected switch {
            "integer" or "number" => kind == JsonValueKind.Number || (kind == JsonValueKind.String && IsNumber(value.GetValue<string>())),
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number ||
                (kind == JsonValueKind.String && bool.TryParse(value.GetValue<string>(), out _)),
            "string" => kind is not (JsonValueKind.Object or JsonValueKind.Array),
            "array" => kind == JsonValueKind.Array,
            "object" => kind == JsonValueKind.Object,
            _ => true
        };
        return ok ? null : $"'{name}' should be {Article(expected)}, not {Describe(kind)}";
    }

    private static bool IsNumber(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static string Article(string type) => type switch {
        "integer" => "an integer",
        "array" => "an array",
        "object" => "an object",
        _ => "a " + type
    };

    private static string Describe(JsonValueKind kind) => kind switch {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        _ => "a boolean"
    };
}

/// <summary>Finds body flags that make HaloPSA send email, SMS or surveys, which raise a write to side-effect.</summary>
internal static class ApiBodyFlags {
    internal static string? FindRaisingFlag(JsonNode? body, IReadOnlyList<string> patterns) {
        return Properties(body)
            .Where(p => patterns.Any(pattern => ApiText.GlobMatch(pattern, p.Key)) && IsTruthy(p.Value))
            .Select(p => p.Key)
            .FirstOrDefault();
    }

    private static IEnumerable<KeyValuePair<string, JsonNode?>> Properties(JsonNode? node) =>
        node switch {
            JsonObject obj => obj.SelectMany(p => Properties(p.Value).Prepend(p)),
            JsonArray array => array.SelectMany(Properties),
            _ => []
        };

    internal static bool IsTruthy(JsonNode? value) =>
        value switch {
            null => false,
            JsonArray array => array.Count > 0,
            JsonObject obj => obj.Count > 0,
            _ => value.GetValueKind() switch {
                JsonValueKind.True => true,
                JsonValueKind.Number => !decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n != 0m,
                JsonValueKind.String => value.GetValue<string>().Trim().ToLowerInvariant() is not ("" or "false" or "0" or "no"),
                _ => false
            }
        };
}
