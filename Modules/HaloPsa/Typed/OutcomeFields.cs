using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Services;

namespace HaloPsaMcp.Modules.HaloPsa.Typed;

internal sealed record OutcomeField(string Label, string? ActionField, bool MandatoryOnForm, bool Shown) {
    public string? Parameter => OutcomeFields.Parameter(ActionField);
}

internal static class OutcomeFields {
    /// <summary>The value HaloPSA's form settings use for a mandatory field (techaction, technew); the API doesn't always enforce it.</summary>
    internal const int MandatoryFlag = 3;

    internal static async Task<JsonElement?> LoadAsync(HaloPsaClient client, int outcomeId, CancellationToken cancellationToken) {
        try {
            return await client.GetCachedAsync<JsonElement>(HaloPsaCacheTier.Reference,
                "/api/Outcome/" + outcomeId.ToString(CultureInfo.InvariantCulture), null,
                [HaloPsaCacheTags.Entity("Outcome", outcomeId)], cancellationToken).ConfigureAwait(false);
        } catch (HaloPsaApiException) {
            return null;
        }
    }

    internal static IReadOnlyList<OutcomeField> Read(JsonElement outcome) =>
        outcome.ValueKind == JsonValueKind.Object && outcome.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array
            ? [.. fields.EnumerateArray().Select(field => {
                var info = field.TryGetProperty("fieldinfo", out var fi) && fi.ValueKind == JsonValueKind.Object ? fi : default;
                var label = (info.ValueKind == JsonValueKind.Object ? HaloPsaJson.String(info, "label") ?? HaloPsaJson.String(info, "name") : null)
                    ?? HaloPsaJson.String(field, "fieldname") ?? "field";
                var actionField = info.ValueKind == JsonValueKind.Object ? HaloPsaJson.String(info, "actions_field_name") : null;
                var flag = HaloPsaJson.Int(field, "techaction");
                return new OutcomeField(label, string.IsNullOrWhiteSpace(actionField) ? null : actionField.Trim(), flag == MandatoryFlag, flag is null or > 0);
            })]
            : [];

    /// <summary>The halopsa_add_action parameter that sets an action field.</summary>
    internal static string? Parameter(string? actionField) {
        if (actionField is null) {
            return null;
        }
        var lower = actionField.ToLowerInvariant();
        if (lower.StartsWith("new_category", StringComparison.Ordinal) && lower.Length == "new_category".Length + 1 && lower[^1] is >= '1' and <= '4') {
            return "category_" + lower[^1];
        }
        return lower switch {
            "note" or "note_html" or "notehtml" => "note",
            "timetaken" => "time_taken",
            "emailto" => "email_to",
            "new_status" => "new_status_id",
            "actioncode" => "fields.chargerate",
            _ => "fields." + actionField
        };
    }

    internal static string Describe(IEnumerable<OutcomeField> fields) =>
        string.Join(", ", fields.Select(f => f.Parameter is { } p ? $"{f.Label} ({p})" : f.Label));
}
