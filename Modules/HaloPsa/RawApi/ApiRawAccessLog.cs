namespace HaloPsaMcp.Modules.HaloPsa.RawApi;

internal static partial class ApiRawAccessLog {
    [LoggerMessage(EventId = 1500, Level = LogLevel.Information, Message = "api_write op={Operation} tier={Tier} record={Record} outcome={Outcome} traceId={TraceId}")]
    public static partial void ApiWrite(this ILogger logger, string operation, string tier, string record, string outcome, string traceId);

    [LoggerMessage(EventId = 1501, Level = LogLevel.Warning, Message = "api_write op={Operation} tier={Tier} record={Record} outcome=rejected reason={Reason} traceId={TraceId}")]
    public static partial void ApiWriteRejected(this ILogger logger, string operation, string tier, string record, string reason, string traceId);

    [LoggerMessage(EventId = 1502, Level = LogLevel.Information, Message = "api_read op={Operation} tier={Tier} outcome=rejected reason={Reason} traceId={TraceId}")]
    public static partial void ApiReadRejected(this ILogger logger, string operation, string tier, string reason, string traceId);

    [LoggerMessage(EventId = 1503, Level = LogLevel.Information, Message = "api_write_cache op={Operation} scope={Scope} resources={Resources} traceId={TraceId}")]
    public static partial void ApiCacheEvicted(this ILogger logger, string operation, string scope, string resources, string traceId);
}
