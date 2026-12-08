namespace HaloPsaMcp.Modules.Common;

internal static partial class HotPathLog {
    [LoggerMessage(EventId = 1000, Message = "HTTP {Method} {Path} → {StatusCode} | req={RequestBytes}B res={ResponseBytes}B elapsed={ElapsedMs}ms")]
    public static partial void HttpRequestCompleted(
        this ILogger logger, LogLevel level, string method, string path, int statusCode,
        long requestBytes, long responseBytes, long elapsedMs);

    [LoggerMessage(EventId = 1100, Level = LogLevel.Warning, Message = "Auth rejected — no Bearer token | path={Path} method={Method}")]
    public static partial void AuthNoBearer(this ILogger logger, string path, string method);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning, Message = "Auth rejected — invalid/expired session | mcp={Hint} path={Path} elapsed={ElapsedMs}ms")]
    public static partial void AuthInvalidSession(this ILogger logger, string hint, string path, long elapsedMs);

    [LoggerMessage(EventId = 1102, Level = LogLevel.Warning, Message = "Auth OK but HaloPSA access expired | mcp={Hint} expiresIn={ExpiresIn}m path={Path}")]
    public static partial void AuthHaloAccessExpired(this ILogger logger, string hint, int expiresIn, string path);

    [LoggerMessage(EventId = 1103, Level = LogLevel.Information, Message = "Auth OK | mcp={Hint} expiresIn={ExpiresIn}m path={Path} elapsed={ElapsedMs}ms")]
    public static partial void AuthOk(this ILogger logger, string hint, int expiresIn, string path, long elapsedMs);

    [LoggerMessage(EventId = 1104, Level = LogLevel.Warning, Message = "Auth rejected — HaloPSA refresh failed | mcp={Hint} path={Path} elapsed={ElapsedMs}ms")]
    public static partial void AuthRefreshFailed(this ILogger logger, string hint, string path, long elapsedMs);

    [LoggerMessage(EventId = 1200, Level = LogLevel.Debug, Message = "handler_audit user={User} handler={Handler} ts={Ts:O} traceId={TraceId} phase=start")]
    public static partial void HandlerAuditStart(this ILogger logger, string? user, string handler, DateTimeOffset ts, string traceId);

    [LoggerMessage(EventId = 1201, Level = LogLevel.Information, Message = "handler_audit user={User} handler={Handler} ts={Ts:O} traceId={TraceId} status=ok")]
    public static partial void HandlerAuditOk(this ILogger logger, string? user, string handler, DateTimeOffset ts, string traceId);

    [LoggerMessage(EventId = 1202, Level = LogLevel.Information, Message = "tool_audit user={User} tool={Tool} args_hash={ArgsHash} ts={Ts:O} traceId={TraceId} status={Status}")]
    public static partial void ToolAudit(
        this ILogger logger, string? user, string tool, string argsHash, DateTimeOffset ts, string traceId, string status);

    [LoggerMessage(EventId = 1203, Level = LogLevel.Warning, Message = "tool_audit user={User} tool={Tool} args_hash={ArgsHash} ts={Ts:O} traceId={TraceId} status={Status}")]
    public static partial void ToolAuditFailed(
        this ILogger logger, Exception exception, string? user, string tool, string argsHash, DateTimeOffset ts, string traceId, string status);

    [LoggerMessage(EventId = 1300, Level = LogLevel.Debug, Message = "HaloPSA {Method} {Endpoint}")]
    public static partial void HaloPsaRequest(this ILogger logger, string method, string endpoint);

    [LoggerMessage(EventId = 1301, Level = LogLevel.Debug, Message = "HaloPSA {Method} {Endpoint} | req={RequestBytes}B")]
    public static partial void HaloPsaRequestWithBody(this ILogger logger, string method, string endpoint, int requestBytes);

    [LoggerMessage(EventId = 1302, Level = LogLevel.Information, Message = "HaloPSA SQL | req={RequestBytes}B sqlLen={SqlLen} sqlHash={SqlHash}")]
    public static partial void HaloPsaSql(this ILogger logger, int requestBytes, int sqlLen, string sqlHash);

    // Trace, not Debug: HTTP mode enables Debug for this namespace, and raw SQL must stay out of production logs.
    [LoggerMessage(EventId = 1303, Level = LogLevel.Trace, Message = "HaloPSA SQL query | sql={Sql}")]
    public static partial void HaloPsaSqlText(this ILogger logger, string sql);

    [LoggerMessage(EventId = 1304, Level = LogLevel.Information, Message = "HaloPSA SQL result | rows={RowCount} cols={ColCount} rawBytes={RawBytes}B")]
    public static partial void HaloPsaSqlResult(this ILogger logger, int rowCount, int colCount, int rawBytes);

    [LoggerMessage(EventId = 1305, Level = LogLevel.Information, Message = "HaloPSA {Method} {Endpoint} | status={StatusCode} req={RequestBytes}B res={ResponseBytes}B elapsed={ElapsedMs}ms")]
    public static partial void HaloPsaResponse(
        this ILogger logger, string method, string endpoint, int statusCode, int requestBytes, int responseBytes, long elapsedMs);

    [LoggerMessage(EventId = 1306, Level = LogLevel.Error, Message = "HaloPSA {Operation} failed | status={StatusCode} bodyBytes={BodyBytes} elapsed={ElapsedMs}ms")]
    public static partial void HaloPsaFailure(this ILogger logger, string operation, int statusCode, int bodyBytes, long elapsedMs);

    [LoggerMessage(EventId = 1307, Level = LogLevel.Warning, Message = "HaloPSA {Operation} rejected | status={StatusCode} body={Body}")]
    public static partial void HaloPsaFailureBody(this ILogger logger, string operation, int statusCode, string body);
}
