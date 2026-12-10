using System.Globalization;
using System.Text.Json;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>Checks tool arguments against the tool's input schema before the SDK binds them to parameters.</summary>
internal static class McpToolArguments {
    private const string BindingErrorPrefix = "The arguments dictionary";

    internal static string? Problem(JsonElement inputSchema, IDictionary<string, JsonElement>? arguments) {
        if (inputSchema.ValueKind != JsonValueKind.Object) {
            return null;
        }
        arguments ??= new Dictionary<string, JsonElement>();
        var missing = Required(inputSchema)
            .Where(name => !arguments.TryGetValue(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            .ToList();
        if (missing.Count > 0) {
            return missing.Count == 1 ? $"{missing[0]} is required." : $"{string.Join(", ", missing)} are required.";
        }
        if (!inputSchema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object) {
            return null;
        }
        return arguments
            .Where(a => a.Value.ValueKind != JsonValueKind.Null && properties.TryGetProperty(a.Key, out _))
            .Select(a => (a.Key, Types: Types(properties.GetProperty(a.Key)), a.Value))
            .Where(a => a.Types.Count > 0 && !a.Types.Any(type => Fits(type, a.Value)))
            .Select(a => $"{a.Key} must be {Describe(a.Types)}.")
            .FirstOrDefault();
    }

    // Booleans sent as "true"/"false" don't bind: unlike numbers, System.Text.Json won't read them from strings.
    internal static void Normalize(JsonElement inputSchema, IDictionary<string, JsonElement>? arguments) {
        if (arguments is null || inputSchema.ValueKind != JsonValueKind.Object
            || !inputSchema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object) {
            return;
        }
        var fixes = arguments
            .Where(a => a.Value.ValueKind == JsonValueKind.String && properties.TryGetProperty(a.Key, out _))
            .Select(a => (a.Key, Types: Types(properties.GetProperty(a.Key)), Bool: AsBoolean(a.Value.GetString())))
            .Where(a => a.Bool is not null && a.Types.Contains("boolean") && !a.Types.Contains("string"))
            .ToList();
        foreach (var (key, _, value) in fixes) {
            arguments[key] = JsonSerializer.SerializeToElement(value!.Value);
        }
    }

    private static bool? AsBoolean(string? text) => text?.Trim().ToLowerInvariant() switch {
        "true" => true,
        "false" => false,
        _ => null
    };

    internal static bool IsBindingError(ArgumentException ex) =>
        ex.Message.StartsWith(BindingErrorPrefix, StringComparison.Ordinal);

    internal static string BindingMessage(ArgumentException ex) =>
        ex.ParamName is { } name ? ex.Message.Replace($" (Parameter '{name}')", "", StringComparison.Ordinal) : ex.Message;

    private static IEnumerable<string> Required(JsonElement schema) =>
        schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
            ? required.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!)
            : [];

    private static List<string> Types(JsonElement property) {
        if (property.ValueKind != JsonValueKind.Object || !property.TryGetProperty("type", out var type)) {
            return [];
        }
        return type.ValueKind switch {
            JsonValueKind.String => [type.GetString()!],
            JsonValueKind.Array => [.. type.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!)],
            _ => []
        };
    }

    // Numbers sent as strings bind: the SDK reads numbers from strings.
    private static bool Fits(string type, JsonElement value) => type switch {
        "integer" => value.ValueKind == JsonValueKind.Number ? value.TryGetInt64(out _) : IsText(value, IsInteger),
        "number" => value.ValueKind == JsonValueKind.Number || IsText(value, IsNumber),
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "array" => value.ValueKind == JsonValueKind.Array,
        "object" => value.ValueKind == JsonValueKind.Object,
        "null" => value.ValueKind == JsonValueKind.Null,
        _ => true
    };

    private static bool IsText(JsonElement value, Func<string, bool> parses) =>
        value.ValueKind == JsonValueKind.String && parses(value.GetString() ?? "");

    private static bool IsInteger(string text) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static bool IsNumber(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static string Describe(List<string> types) =>
        string.Join(" or ", types.Where(t => t != "null").Select(t => t switch {
            "integer" => "an integer",
            "array" => "an array",
            "object" => "an object",
            var other => "a " + other
        }));
}
