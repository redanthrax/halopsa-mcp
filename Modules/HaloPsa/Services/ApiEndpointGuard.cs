using System.Globalization;
using System.Text.Json.Nodes;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

/// <summary>Validates raw API paths and bodies before they reach HaloPSA, whatever the catalog or policy allows.</summary>
internal static class ApiEndpointGuard {
    internal static void ValidatePath(string? endpoint) {
        if (string.IsNullOrWhiteSpace(endpoint)) {
            throw new ToolInputException("endpoint is required");
        }

        if (!endpoint.StartsWith('/')) {
            throw new ToolInputException("endpoint must be a relative path starting with /");
        }

        if (endpoint.Contains("://", StringComparison.Ordinal)) {
            throw new ToolInputException("absolute URLs are not allowed");
        }

        if (endpoint.Contains("..", StringComparison.Ordinal)) {
            throw new ToolInputException("path traversal is not allowed");
        }

        if (endpoint.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '#')) {
            throw new ToolInputException("endpoint must not contain whitespace, control characters, '\\' or '#'");
        }

        if (!endpoint.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) {
            throw new ToolInputException("endpoint must start with /api/");
        }

        var segments = endpoint.Split('?', 2)[0].Split('/');
        if (segments.Contains(".") || segments.Skip(1).SkipLast(1).Contains("")) {
            throw new ToolInputException("endpoint must not contain '.' or empty path segments");
        }

        // The catalog matches the path as written but HaloPSA routes the decoded one, so an encoded letter could match a different route.
        if (EncodesPathSyntax(endpoint.Split('?', 2)[0])) {
            throw new ToolInputException("endpoint must not percent-encode letters, digits, '/', '\\', '%', '?', '#' or -._~ in its path");
        }
    }

    private static bool EncodesPathSyntax(string path) {
        for (var i = path.IndexOf('%', StringComparison.Ordinal); i >= 0 && i + 2 < path.Length; i = path.IndexOf('%', i + 1)) {
            if (int.TryParse(path.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)
                && (char.IsAsciiLetterOrDigit((char)code) || (char)code is '-' or '.' or '_' or '~' or '/' or '\\' or '%' or '?' or '#')) {
                return true;
            }
        }
        return false;
    }

    internal static void RejectReportWrite(string endpoint, string method) {
        var path = endpoint.Split('?', 2)[0];
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
            path.StartsWith("/api/report", StringComparison.OrdinalIgnoreCase)) {
            throw new ToolInputException($"{method.ToUpperInvariant()} to /api/Report is not allowed: use halopsa_query or halopsa_run_report");
        }
    }

    /// <summary>Runs the <see cref="SqlGuard"/> over every string property whose name contains "sql", at any depth.</summary>
    internal static void CheckSql(JsonNode? body) {
        var rejected = SqlValues(body).Select(SqlGuard.Inspect).FirstOrDefault(g => !g.Ok);
        if (rejected is not null) {
            throw new ToolInputException($"SQL in body rejected by guard: {rejected.Reason}");
        }
    }

    private static IEnumerable<string> SqlValues(JsonNode? node) =>
        node switch {
            JsonObject obj => obj.SelectMany(p => IsSqlString(p.Key, p.Value)
                ? SqlValues(p.Value).Prepend(p.Value!.GetValue<string>())
                : SqlValues(p.Value)),
            JsonArray array => array.SelectMany(SqlValues),
            _ => []
        };

    private static bool IsSqlString(string name, JsonNode? value) =>
        name.Contains("sql", StringComparison.OrdinalIgnoreCase) &&
        value is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String;
}
