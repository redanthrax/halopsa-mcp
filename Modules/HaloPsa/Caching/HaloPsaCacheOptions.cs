using System.Globalization;

namespace HaloPsaMcp.Modules.HaloPsa.Caching;

internal enum HaloPsaCacheMode {
    Off,
    Memory,
    Redis
}

internal enum HaloPsaCacheTier {
    Reference,
    Entity,
    List,
    Sql
}

internal sealed class HaloPsaCacheOptions {
    internal const string ModeEnv = "HALOPSA_CACHE";
    internal const string TiersEnv = "HALOPSA_CACHE_TIERS";
    internal const string MaxEntryBytesEnv = "HALOPSA_CACHE_MAX_ENTRY_BYTES";
    internal const string MemoryLimitMbEnv = "HALOPSA_CACHE_MEMORY_LIMIT_MB";

    private static readonly Dictionary<HaloPsaCacheTier, int> DefaultTtlSeconds = new() {
        [HaloPsaCacheTier.Reference] = 900,
        [HaloPsaCacheTier.Entity] = 60,
        [HaloPsaCacheTier.List] = 30,
        [HaloPsaCacheTier.Sql] = 60
    };

    public HaloPsaCacheMode Mode { get; init; } = HaloPsaCacheMode.Memory;
    public IReadOnlySet<HaloPsaCacheTier> Tiers { get; init; } = new HashSet<HaloPsaCacheTier> { HaloPsaCacheTier.Reference };
    public IReadOnlyDictionary<HaloPsaCacheTier, TimeSpan> Ttls { get; init; } =
        DefaultTtlSeconds.ToDictionary(kv => kv.Key, kv => TimeSpan.FromSeconds(kv.Value));
    public long MaxEntryBytes { get; init; } = 1024 * 1024;
    public long MemoryLimitBytes { get; init; } = 64L * 1024 * 1024;

    public bool IsEnabled => Mode != HaloPsaCacheMode.Off && Tiers.Count > 0;

    public static HaloPsaCacheOptions Off { get; } = new() { Mode = HaloPsaCacheMode.Off };

    internal static string TtlEnv(HaloPsaCacheTier tier) =>
        $"HALOPSA_CACHE_{tier.ToString().ToUpperInvariant()}_TTL_SECONDS";

    public static HaloPsaCacheOptions FromConfiguration(IConfiguration configuration) {
        ArgumentNullException.ThrowIfNull(configuration);

        var mode = (configuration[ModeEnv] ?? "memory").Trim().ToLowerInvariant() switch {
            "off" => HaloPsaCacheMode.Off,
            "memory" or "" => HaloPsaCacheMode.Memory,
            "redis" => HaloPsaCacheMode.Redis,
            var other => throw new InvalidOperationException(
                $"Unknown {ModeEnv} '{other}'. Supported values: off, memory, redis.")
        };

        var ttls = new Dictionary<HaloPsaCacheTier, TimeSpan>();
        foreach (var (tier, fallback) in DefaultTtlSeconds) {
            ttls[tier] = TimeSpan.FromSeconds(ReadInt(configuration, TtlEnv(tier), fallback, min: 0));
        }

        var tiers = new HashSet<HaloPsaCacheTier>();
        foreach (var name in (configuration[TiersEnv] ?? "reference")
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (string.Equals(name, "none", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            if (!Enum.TryParse<HaloPsaCacheTier>(name, ignoreCase: true, out var tier) || int.TryParse(name, out _)) {
                throw new InvalidOperationException(
                    $"Unknown tier '{name}' in {TiersEnv}. Supported values: reference, entity, list, sql, none.");
            }
            if (ttls[tier] > TimeSpan.Zero) {
                tiers.Add(tier);
            }
        }

        return new HaloPsaCacheOptions {
            Mode = mode,
            Tiers = tiers,
            Ttls = ttls,
            MaxEntryBytes = ReadInt(configuration, MaxEntryBytesEnv, 1024 * 1024, min: 1),
            MemoryLimitBytes = ReadInt(configuration, MemoryLimitMbEnv, 64, min: 1) * 1024L * 1024L
        };
    }

    private static int ReadInt(IConfiguration configuration, string name, int fallback, int min) {
        var raw = configuration[name];
        if (string.IsNullOrWhiteSpace(raw)) {
            return fallback;
        }
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < min) {
            throw new InvalidOperationException($"{name} must be an integer >= {min}.");
        }
        return value;
    }
}
