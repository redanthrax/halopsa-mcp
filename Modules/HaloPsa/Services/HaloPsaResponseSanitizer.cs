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

    internal static bool IsTokenRefreshFailure(Exception ex) =>
        ex is HttpRequestException { Message: var message } &&
        message.StartsWith("Token refresh failed", StringComparison.Ordinal);

    internal const string LogUpstreamErrorsEnv = "HALOPSA_LOG_UPSTREAM_ERRORS";
    private const int UpstreamExcerptLength = 500;

    // Off by default: 4xx bodies can echo request data. Operators turn it on briefly to diagnose rejections.
    internal static bool LogUpstreamErrors =>
        Environment.GetEnvironmentVariable(LogUpstreamErrorsEnv) is "1" or "true";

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
