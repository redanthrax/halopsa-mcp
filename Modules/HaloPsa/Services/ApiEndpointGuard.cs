using System.Text.Json;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

/// <summary>Validates halopsa_api_call paths before they reach HaloPSA.</summary>
internal static class ApiEndpointGuard {
    private static readonly HashSet<string> AllowedMethods =
        new(StringComparer.OrdinalIgnoreCase) { "GET", "POST", "PUT" };

    internal static void Validate(string endpoint, string method, string? body = null) {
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

        if (!endpoint.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) {
            throw new ToolInputException("endpoint must start with /api/");
        }

        if (!AllowedMethods.Contains(method)) {
            throw new ToolInputException("method must be GET, POST, or PUT");
        }

        var path = endpoint.Split('?', 2)[0];
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) &&
            path.StartsWith("/api/report", StringComparison.OrdinalIgnoreCase)) {
            throw new ToolInputException("POST/PUT to /api/Report is not allowed: use halopsa_query or halopsa_run_report");
        }

        if (!string.IsNullOrWhiteSpace(body)) {
            JsonDocument doc;
            try {
                doc = JsonDocument.Parse(body);
            } catch (JsonException) {
                throw new ToolInputException("body must be valid JSON");
            }
            using var _ = doc;
            foreach (var sql in SqlValues(doc.RootElement)) {
                var guard = SqlGuard.Inspect(sql);
                if (!guard.Ok) {
                    throw new ToolInputException($"SQL in body rejected by guard: {guard.Reason}");
                }
            }
        }
    }

    private static IEnumerable<string> SqlValues(JsonElement element) {
        switch (element.ValueKind) {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject()) {
                    if (property.Name.Contains("sql", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.String) {
                        yield return property.Value.GetString()!;
                    }
                    foreach (var nested in SqlValues(property.Value)) {
                        yield return nested;
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray()) {
                    foreach (var nested in SqlValues(item)) {
                        yield return nested;
                    }
                }
                break;
        }
    }
}
