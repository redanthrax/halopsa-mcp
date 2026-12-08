namespace HaloPsaMcp.Modules.Common.Models;

/// <summary>The organisation's time zone from HALOPSA_TIMEZONE (IANA id); UTC when unset.</summary>
internal static class OrgTimeZone {
    internal const string EnvName = "HALOPSA_TIMEZONE";

    internal static TimeZoneInfo? Configured {
        get {
            var id = Environment.GetEnvironmentVariable(EnvName);
            if (string.IsNullOrWhiteSpace(id)) {
                return null;
            }
            return TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out var zone) ? zone : null;
        }
    }

    // HaloPSA's utcoffset is minutes behind UTC (UTC-8 = 480).
    internal static int UtcOffsetMinutes(DateTimeOffset at) =>
        Configured is { } zone ? (int)-zone.GetUtcOffset(at).TotalMinutes : 0;
}
