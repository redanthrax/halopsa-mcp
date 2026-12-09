using System.Globalization;
using HaloPsaMcp.Modules.Common.Security;
using HaloPsaMcp.Modules.HaloPsa.Events;

namespace HaloPsaMcp.Modules.Channel;

internal sealed record ChannelOptions {
    internal const string ServerUrlEnv = "HALOPSA_CHANNEL_SERVER_URL";
    internal const string PollSecondsEnv = "HALOPSA_CHANNEL_POLL_SECONDS";
    internal const string MaxPerPollEnv = "HALOPSA_CHANNEL_MAX_PER_POLL";
    internal const string RecordTypesEnv = "HALOPSA_CHANNEL_RECORD_TYPES";
    internal const string EventsEnv = "HALOPSA_CHANNEL_EVENTS";
    internal const string AgentIdsEnv = "HALOPSA_CHANNEL_AGENT_IDS";
    internal const string RecordIdsEnv = "HALOPSA_CHANNEL_RECORD_IDS";
    internal const string DataDirEnv = "HALOPSA_CHANNEL_DATA_DIR";
    internal const string CallbackPortEnv = "HALOPSA_CHANNEL_CALLBACK_PORT";
    internal const string AutoOpenLoginEnv = "HALOPSA_AUTO_OPEN_LOGIN";
    internal const string BindAllEnv = "HTTP_BIND_ALL";

    internal const int DefaultCallbackPort = 3335;

    public required Uri ServerUrl { get; init; }
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxPerPoll { get; init; } = 10;
    public IReadOnlySet<string> RecordTypes { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<string> Events { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlySet<int> AgentIds { get; init; } = new HashSet<int>();
    public IReadOnlySet<int> RecordIds { get; init; } = new HashSet<int>();
    public required string DataDir { get; init; }
    public int CallbackPort { get; init; } = DefaultCallbackPort;
    public bool OpenBrowser { get; init; } = true;

    /// <summary>Accept the sign-in redirect on every interface, for a container whose port is published to the host's loopback.</summary>
    public bool CallbackOnAllInterfaces { get; init; }

    public Uri RedirectUri => new($"http://127.0.0.1:{CallbackPort.ToString(CultureInfo.InvariantCulture)}/callback");

    public static ChannelOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);
        return new ChannelOptions {
            ServerUrl = ReadServerUrl(configuration[ServerUrlEnv]),
            PollInterval = TimeSpan.FromSeconds(ReadInt(configuration, PollSecondsEnv, 15, 5, 3600)),
            MaxPerPoll = ReadInt(configuration, MaxPerPollEnv, 10, 1, 50),
            RecordTypes = ReadRecordTypes(configuration[RecordTypesEnv]),
            Events = List(configuration[EventsEnv]).Select(e => string.Join(' ', e.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)))
                .ToHashSet(StringComparer.Ordinal),
            AgentIds = ReadIds(configuration, AgentIdsEnv),
            RecordIds = ReadIds(configuration, RecordIdsEnv),
            DataDir = string.IsNullOrWhiteSpace(configuration[DataDirEnv]) ? DefaultDataDir() : configuration[DataDirEnv]!,
            CallbackPort = ReadInt(configuration, CallbackPortEnv, DefaultCallbackPort, 1024, 65535),
            OpenBrowser = configuration[AutoOpenLoginEnv] is not ("0" or "false" or "no" or "off"),
            CallbackOnAllInterfaces = HttpStartupGuards.IsTruthy(configuration[BindAllEnv])
        };
    }

    private static string DefaultDataDir() {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(root)
            ? Path.Combine("data", "channel")
            : Path.Combine(root, "halopsa-mcp", "channel");
    }

    private static Uri ReadServerUrl(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            throw new InvalidOperationException(
                $"{ServerUrlEnv} is required: the MCP endpoint of your HTTP deployment, e.g. https://mcp.example.com/mcp");
        }
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var url) ||
            !(url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)) ||
            !string.IsNullOrEmpty(url.UserInfo)) {
            throw new InvalidOperationException($"{ServerUrlEnv} must be an https URL (http only for localhost), without credentials.");
        }
        return url;
    }

    private static HashSet<string> ReadRecordTypes(string? raw) {
        var types = List(raw).Select(t => t.ToLowerInvariant().Replace(' ', '_')).ToHashSet(StringComparer.Ordinal);
        var unknown = types.Where(t => !EventInboxDeliveries.RecordTypes.Contains(t, StringComparer.Ordinal)).ToList();
        return unknown.Count == 0
            ? types
            : throw new InvalidOperationException(
                $"{RecordTypesEnv} has unknown record types ({string.Join(", ", unknown)}); use {string.Join(", ", EventInboxDeliveries.RecordTypes)}.");
    }

    private static HashSet<int> ReadIds(IConfiguration configuration, string name) =>
        List(configuration[name]).Select(v =>
            int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
                ? id
                : throw new InvalidOperationException($"{name} must be a comma-separated list of positive integers.")).ToHashSet();

    private static string[] List(string? raw) =>
        (raw ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static int ReadInt(IConfiguration configuration, string name, int fallback, int min, int max) {
        var raw = configuration[name];
        if (string.IsNullOrWhiteSpace(raw)) {
            return fallback;
        }
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw new InvalidOperationException($"{name} must be an integer from {min} to {max}.");
    }
}
