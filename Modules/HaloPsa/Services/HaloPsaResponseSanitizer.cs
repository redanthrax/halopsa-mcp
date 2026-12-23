using HaloPsaMcp.Modules.Common.Models;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using HaloPsaMcp.Modules.Common;
using HaloPsaMcp.Modules.Common.Security;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

/// <summary>
/// Prevents HaloPSA upstream response bodies (PII, SQL errors, token fragments)
/// from reaching logs, browser pages, or MCP tool output.
/// </summary>
internal static class HaloPsaResponseSanitizer {
    internal static string SafeFailureMessage(string operation, HttpStatusCode status) =>
        $"{operation} failed ({(int)status}).";

    internal static HaloPsaApiException ApiException(string operation, HttpStatusCode status) =>
        new(SafeFailureMessage(operation, status), status);

    internal const string ForbiddenReason =
        "your HaloPSA account isn't allowed to do this (check the agent's role or the API application's permissions).";

    internal static HaloPsaApiException ApiException(string operation, HttpStatusCode status, string? body) =>
        (ClientErrorMessage(status, body) ?? (status == HttpStatusCode.Forbidden ? ForbiddenReason : null)) is { } reason
            ? new($"{operation} failed ({(int)status}): {reason}", status)
            : ApiException(operation, status);

    internal const int MaxClientErrorChars = 300;
    private const int MaxPlainTextBody = 1000;

    /// <summary>
    /// The human message from a 4xx body: <c>Message</c> of a JSON body (HaloPSA serialises its .NET exception),
    /// a JSON string, or short plain text. Never HTML, other JSON, stack traces or anything from a 5xx.
    /// </summary>
    internal static string? ClientErrorMessage(HttpStatusCode status, string? body) {
        if ((int)status is < 400 or >= 500 || string.IsNullOrWhiteSpace(body)) {
            return null;
        }
        var text = body.Trim();
        return CleanReason(text[0] is '{' or '[' or '"' ? JsonMessage(text) : PlainText(text));
    }

    internal const string SqlRejectedPrefix = "HaloPSA rejected the SQL";

    /// <summary>The report endpoint answers 200 with <c>report.loaded=false</c> and <c>report.load_error</c> for SQL it rejects.</summary>
    internal static HaloPsaApiException SqlRejected(string? loadError) =>
        CleanReason(loadError is null ? null : PlainText(loadError.Trim())) is { } reason
            ? new($"{SqlRejectedPrefix}: {reason}")
            : new($"{SqlRejectedPrefix}.");

    internal static HaloPsaApiException ReportNotLoaded(int reportId, string? loadError) =>
        CleanReason(loadError is null ? null : PlainText(loadError.Trim())) is { } reason
            ? new($"HaloPSA couldn't run report {reportId}: {reason}")
            : new($"HaloPSA couldn't run report {reportId}.");

    internal static bool IsSqlRejection(Exception ex) =>
        ex is HaloPsaApiException { Message: var message } &&
        message.StartsWith(SqlRejectedPrefix, StringComparison.Ordinal);

    private static string? CleanReason(string? message) {
        if (string.IsNullOrWhiteSpace(message)) {
            return null;
        }
        var clean = string.Join(' ', RedactText(LogValue.Clean(message.Replace("\n", " ", StringComparison.Ordinal)))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length == 0 ? null
            : clean.Length <= MaxClientErrorChars ? clean
            : clean[..MaxClientErrorChars].TrimEnd() + "…";
    }

    private static string? JsonMessage(string text) {
        try {
            var json = System.Text.Json.JsonElement.Parse(text);
            return json.ValueKind switch {
                System.Text.Json.JsonValueKind.String => PlainText(json.GetString() ?? ""),
                System.Text.Json.JsonValueKind.Object => json.EnumerateObject()
                    .Where(p => string.Equals(p.Name, "Message", StringComparison.OrdinalIgnoreCase)
                        && p.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    .Select(p => p.Value.GetString())
                    .FirstOrDefault(),
                _ => null
            };
        } catch (System.Text.Json.JsonException) {
            return null;
        }
    }

    private static string? PlainText(string text) {
        if (text.Length > MaxPlainTextBody || text.StartsWith('<')
            || text.Contains("<html", StringComparison.OrdinalIgnoreCase) || text.Contains("<!doctype", StringComparison.OrdinalIgnoreCase)) {
            return null;
        }
        var stack = text.IndexOf("   at ", StringComparison.Ordinal);
        return stack >= 0 ? text[..stack] : text;
    }

    private static readonly System.Text.RegularExpressions.Regex BearerPattern = new(
        @"(?i)\bbearer\s+\S+", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly System.Text.RegularExpressions.Regex JwtPattern = new(
        @"\beyJ[\w-]+\.[\w-]+\.[\w-]*", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly System.Text.RegularExpressions.Regex LongTokenPattern = new(
        @"[A-Za-z0-9+/=_-]{40,}", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly System.Text.RegularExpressions.Regex AssignmentPattern = new(
        """(?<key>[A-Za-z_][A-Za-z0-9_-]*)(?<sep>"?\s*[:=]\s*"?)(?<value>[^\s",;&]+)""",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Masks values of secret-like keys, bearer tokens, JWTs and long token-like runs in free text.</summary>
    internal static string RedactText(string text) {
        var masked = AssignmentPattern.Replace(text, m => RawApi.ApiRedactor.IsSecretName(m.Groups["key"].Value)
            ? m.Groups["key"].Value + m.Groups["sep"].Value + RawApi.ApiRedactor.Mask
            : m.Value);
        masked = BearerPattern.Replace(masked, "Bearer " + RawApi.ApiRedactor.Mask);
        masked = JwtPattern.Replace(masked, RawApi.ApiRedactor.Mask);
        return LongTokenPattern.Replace(masked, RawApi.ApiRedactor.Mask);
    }

    internal static bool IsTokenRefreshFailure(Exception ex) =>
        ex is HttpRequestException { Message: var message } &&
        message.StartsWith("Token refresh failed", StringComparison.Ordinal);

    internal const string LogUpstreamErrorsEnv = "HALOPSA_LOG_UPSTREAM_ERRORS";
    private const int UpstreamExcerptLength = 500;

    // Off by default: 4xx bodies can echo request data. Operators turn it on briefly to diagnose rejections.
    internal static bool LogUpstreamErrors =>
        AppSettings.Get(LogUpstreamErrorsEnv) is "1" or "true";

    internal static string UpstreamExcerpt(string body) {
        var clean = LogValue.Clean(body);
        return clean.Length <= UpstreamExcerptLength ? clean : clean[..UpstreamExcerptLength] + "…";
    }

    internal static void LogFailure(
        ILogger? logger,
        string operation,
        HttpStatusCode status,
        int bodyBytes,
        long elapsedMs,
        Func<string>? body = null) {
        logger?.HaloPsaFailure(operation, (int)status, bodyBytes, elapsedMs);
        if (logger is not null && body is not null && (int)status is >= 400 and < 500 && LogUpstreamErrors) {
            logger.HaloPsaFailureBody(operation, (int)status, UpstreamExcerpt(body()));
        }
    }

    internal static string SqlLogFingerprint(string sql) {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sql));
        return Convert.ToHexString(bytes)[..12].ToLowerInvariant();
    }
}
