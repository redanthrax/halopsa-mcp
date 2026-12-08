using System.Globalization;
using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

internal static class QueryRowValues {
    public static int GetInt32(this IReadOnlyDictionary<string, object> row, string column) =>
        (int)Math.Round(row.GetDouble(column));

    public static double GetDouble(this IReadOnlyDictionary<string, object> row, string column) {
        if (!row.TryGetValue(column, out var value) || value is null) {
            return 0;
        }
        if (value is JsonElement element) {
            return element.ValueKind switch {
                JsonValueKind.Number => element.GetDouble(),
                JsonValueKind.String when double.TryParse(
                    element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => 0,
            };
        }
        return value is IConvertible convertible ? convertible.ToDouble(CultureInfo.InvariantCulture) : 0;
    }

    public static string GetString(this IReadOnlyDictionary<string, object> row, string column) {
        if (!row.TryGetValue(column, out var value) || value is null) {
            return "";
        }
        if (value is JsonElement element) {
            return element.ValueKind switch {
                JsonValueKind.String => element.GetString() ?? "",
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                _ => element.GetRawText(),
            };
        }
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }
}
