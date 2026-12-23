using System.Text.Json;
using System.Text.Json.Nodes;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>Shrinks generated tool input schemas: every tool's schema is sent to the model on each session.</summary>
internal static class McpToolSchemas {
    private const string OptionalPrefix = "Optional ";

    internal static JsonElement Compact(JsonElement inputSchema) {
        if (JsonNode.Parse(inputSchema.GetRawText()) is not JsonObject schema || schema["properties"] is not JsonObject properties) {
            return inputSchema;
        }
        var required = schema["required"] is JsonArray names
            ? names.Select(n => n?.GetValue<string>()).ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (var (name, value) in properties) {
            if (value is not JsonObject property || required.Contains(name)) {
                continue;
            }
            if (property.TryGetPropertyValue("default", out var fallback) && fallback is null) {
                property.Remove("default");
                if (property["type"] is JsonArray types && types.Count == 2 && types.Any(t => t?.GetValue<string>() == "null")) {
                    property["type"] = types.First(t => t?.GetValue<string>() != "null")!.GetValue<string>();
                }
            }
            if (property["description"]?.GetValue<string>() is { } description
                && description.StartsWith(OptionalPrefix, StringComparison.Ordinal) && description.Length > OptionalPrefix.Length) {
                property["description"] = char.ToUpperInvariant(description[OptionalPrefix.Length]) + description[(OptionalPrefix.Length + 1)..];
            }
        }
        return JsonSerializer.SerializeToElement(schema);
    }
}
