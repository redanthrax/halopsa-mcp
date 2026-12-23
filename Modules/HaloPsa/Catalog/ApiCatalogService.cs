using HaloPsaMcp.Modules.Common.Models;
namespace HaloPsaMcp.Modules.HaloPsa.Catalog;

internal sealed record ApiCatalogOptions {
    internal static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);
    internal static readonly TimeSpan DefaultRetry = TimeSpan.FromHours(1);

    public bool Enabled { get; init; } = true;
    public string? SpecFile { get; init; }
    public TimeSpan Ttl { get; init; } = DefaultTtl;
    public TimeSpan RetryAfterFailure { get; init; } = DefaultRetry;

    internal static ApiCatalogOptions FromEnvironment() {
        var mode = AppSettings.Get("HALOPSA_API_CATALOG")?.Trim();
        var specFile = AppSettings.Get("HALOPSA_SPEC_FILE")?.Trim();
        return new ApiCatalogOptions {
            Enabled = mode is null || !(mode.Equals("off", StringComparison.OrdinalIgnoreCase) ||
                mode.Equals("false", StringComparison.OrdinalIgnoreCase) || mode == "0"),
            SpecFile = string.IsNullOrEmpty(specFile) ? null : specFile
        };
    }
}

internal sealed record ApiCatalogStatus {
    public required string State { get; init; }
    public int Operations { get; init; }
    public string? Source { get; init; }
    public string? CacheBackend { get; init; }
    public string? SpecHash { get; init; }
    public string? ApiVersion { get; init; }
    public DateTimeOffset? FetchedAt { get; init; }
    public DateTimeOffset? LoadedAt { get; init; }
    public string? LastError { get; init; }
}

/// <summary>Holds the current operation catalog; unavailable until the background loader succeeds.</summary>
internal sealed class ApiCatalogService {
    private volatile Snapshot _snapshot = new(null, new ApiCatalogStatus { State = "loading" });

    public ApiCatalog? Catalog => _snapshot.Catalog;

    public bool IsAvailable => _snapshot.Catalog is not null;

    public ApiCatalogStatus Status => _snapshot.Status;

    internal void SetLoaded(ApiCatalog catalog, string source, string? cacheBackend, DateTimeOffset fetchedAt, DateTimeOffset loadedAt) =>
        _snapshot = new Snapshot(catalog, new ApiCatalogStatus {
            State = "loaded",
            Operations = catalog.Operations.Count,
            Source = source,
            CacheBackend = cacheBackend,
            SpecHash = catalog.Data.SpecHash,
            ApiVersion = catalog.Data.ApiVersion,
            FetchedAt = fetchedAt,
            LoadedAt = loadedAt
        });

    /// <summary>Records a failed refresh; a catalog loaded earlier stays in service.</summary>
    internal void SetFailed(string reason) {
        var current = _snapshot;
        _snapshot = current.Catalog is null
            ? new Snapshot(null, new ApiCatalogStatus { State = "unavailable", LastError = reason })
            : current with { Status = current.Status with { LastError = reason } };
    }

    internal void SetDisabled() =>
        _snapshot = new Snapshot(null, new ApiCatalogStatus { State = "disabled" });

    private sealed record Snapshot(ApiCatalog? Catalog, ApiCatalogStatus Status);
}
