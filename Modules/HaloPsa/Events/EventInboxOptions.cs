using System.Globalization;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using HaloPsaMcp.Modules.Mcp;

namespace HaloPsaMcp.Modules.HaloPsa.Events;

internal sealed class EventInboxOptions {
    internal const string RetentionHoursEnv = "HALOPSA_EVENTS_RETENTION_HOURS";
    internal const string MaxEnv = "HALOPSA_EVENTS_MAX";
    internal const string ClaimTimeoutMinutesEnv = "HALOPSA_EVENTS_CLAIM_TIMEOUT_MINUTES";
    internal const int NoteMaxLength = 500;

    // HaloPSA retries a failed delivery about every 3 seconds; a day covers any retry run.
    internal static readonly TimeSpan DedupeWindow = TimeSpan.FromHours(24);

    public TimeSpan Retention { get; init; } = TimeSpan.FromHours(168);
    public int MaxEntries { get; init; } = 10_000;
    public TimeSpan ClaimTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Whether HaloPSA can deliver webhooks here: HTTP mode with the receiver's secret set.</summary>
    internal static bool ReceiverConfigured => McpRuntime.HostMode == McpHostMode.Http && HaloPsaWebhookEndpoint.IsEnabled;

    public static EventInboxOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        return new EventInboxOptions {
            Retention = TimeSpan.FromHours(ReadInt(configuration, RetentionHoursEnv, 168, 1, 24 * 366)),
            MaxEntries = ReadInt(configuration, MaxEnv, 10_000, 1, 1_000_000),
            ClaimTimeout = TimeSpan.FromMinutes(ReadInt(configuration, ClaimTimeoutMinutesEnv, 30, 1, 7 * 24 * 60))
        };
    }

    private static int ReadInt(IConfiguration configuration, string name, int fallback, int min, int max) {
        var raw = configuration[name];
        if (string.IsNullOrWhiteSpace(raw)) {
            return fallback;
        }
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min || value > max) {
            throw new InvalidOperationException($"{name} must be an integer from {min} to {max}.");
        }
        return value;
    }
}
