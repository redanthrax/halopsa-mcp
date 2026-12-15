using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Catalog;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Typed;

/// <summary>Extra <c>POST /Actions</c> fields a caller passes to halopsa_add_action, checked before they're sent.</summary>
internal static class ActionFieldInput {
    private static readonly HashSet<string> OwnParameters = new(StringComparer.OrdinalIgnoreCase) {
        "ticket_id", "outcome_id", "new_status", "sendemail", "hiddenfromuser", "note", "note_html", "notehtml", "timetaken", "emailto",
        "attachments", "new_category1", "new_category2", "new_category3", "new_category4"
    };

    private static readonly Dictionary<string, string> LegacyFieldAliases = new(StringComparer.OrdinalIgnoreCase) {
        ["actioncode"] = "chargerate"
    };

    internal static Dictionary<string, JsonElement> Parse(
        JsonElement? fields, IReadOnlyList<string?> categories, ApiCatalog? catalog, IReadOnlyList<string> sideEffectFlags) {
        ArgumentNullException.ThrowIfNull(categories);
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in Object(fields).EnumerateObject()) {
            if (OwnParameters.Contains(property.Name)) {
                throw new ToolInputException($"fields.{property.Name} has its own parameter on halopsa_add_action; use that.");
            }
            if (string.Equals(property.Name, "dont_do_rules", StringComparison.OrdinalIgnoreCase)
                || sideEffectFlags.Any(flag => ApiText.GlobMatch(flag, property.Name))) {
                throw new ToolInputException(
                    $"fields.{property.Name} can't be set here: emails go through send_email/email_to and tenant rules always run. " +
                    $"Use {ApiRawAccess.InvokeTool} for that.");
            }
            result[property.Name] = property.Value;
        }

        if (catalog?.Data.Schemas.TryGetValue("Actions", out var schema) == true && !schema.Truncated) {
            var known = schema.Fields.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (legacy, canonical) in LegacyFieldAliases) {
                if (result.TryGetValue(legacy, out var legacyValue) && !known.Contains(legacy) && known.Contains(canonical)) {
                    result.Remove(legacy);
                    result.TryAdd(canonical, legacyValue);
                }
            }
            var unknown = result.Keys.FirstOrDefault(name => !known.Contains(name));
            if (unknown is not null) {
                var suggestions = ApiBodyValidator.Suggest(unknown, known);
                throw new ToolInputException($"fields.{unknown} isn't an action field" +
                    (suggestions.Count > 0 ? $" (did you mean {string.Join(", ", suggestions.Select(s => "'" + s + "'"))}?)" : "") +
                    "; HaloPSA would silently drop it.");
            }
        }

        foreach (var (value, index) in categories.Select((value, index) => (value, index)).Where(c => !string.IsNullOrWhiteSpace(c.value))) {
            result["new_category" + (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)] = JsonSerializer.SerializeToElement(value!.Trim());
        }
        return result;
    }

    private static JsonElement Object(JsonElement? fields) {
        if (fields is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) {
            return JsonElement.Parse("{}");
        }
        if (value.ValueKind == JsonValueKind.String) {
            var text = value.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(text)) {
                return JsonElement.Parse("{}");
            }
            try {
                return Object(JsonElement.Parse(text));
            } catch (JsonException) {
                throw new ToolInputException("fields must be a JSON object of action field names and values");
            }
        }
        return value.ValueKind == JsonValueKind.Object
            ? value
            : throw new ToolInputException("fields must be a JSON object of action field names and values");
    }
}
