using System.Text.Json.Nodes;
using HaloPsaMcp.Modules.HaloPsa.Caching;
using HaloPsaMcp.Modules.HaloPsa.Catalog;

namespace HaloPsaMcp.Modules.HaloPsa.RawApi;

internal sealed record ApiReadCaching(HaloPsaCacheTier Tier, IReadOnlyList<string> Tags);

/// <summary>What a write evicts: resource tags, or <see cref="Tags"/> null for the tenant-wide fallback.</summary>
internal sealed record ApiWriteEviction(IReadOnlyList<string>? Tags, IReadOnlyList<string> Resources) {
    internal static readonly ApiWriteEviction Global = new(null, []);

    public string Scope => Tags is null ? "global" : "resource";
}

/// <summary>Per-operation read caching and write eviction, derived from the catalog area and the overlay.</summary>
internal sealed class ApiCachePolicy {
    private const int MaxIdsPerWrite = 100;

    private readonly HashSet<string> _referenceAreas;
    private readonly Dictionary<string, string> _resources;
    private readonly Dictionary<string, List<OverlayWriteDependency>> _dependencies;

    internal ApiCachePolicy(ApiCatalogOverlay overlay) {
        ArgumentNullException.ThrowIfNull(overlay);
        _referenceAreas = new HashSet<string>(overlay.ReferenceAreas, StringComparer.OrdinalIgnoreCase);
        _resources = new Dictionary<string, string>(overlay.CacheResources, StringComparer.OrdinalIgnoreCase);
        _dependencies = new Dictionary<string, List<OverlayWriteDependency>>(overlay.WriteDependencies, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>How a GET is cached, or null when it never is (read-sensitive, or blocked and unlocked).</summary>
    internal ApiReadCaching? Read(ApiOperation op, ApiPathMatch match) {
        if (op.Tier != ApiRiskTier.Read) {
            return null;
        }
        var tier = _referenceAreas.Contains(op.Area) ? HaloPsaCacheTier.Reference
            : match.PathValues.Count > 0 ? HaloPsaCacheTier.Entity
            : HaloPsaCacheTier.List;
        if (Resource(op.Area) is not { } resource) {
            return new ApiReadCaching(tier, []);
        }
        return new ApiReadCaching(tier, [EntityId(match) is { } id
            ? HaloPsaCacheTags.Entity(resource, id)
            : HaloPsaCacheTags.Collection(resource)]);
    }

    internal ApiWriteEviction Write(ApiOperation op, ApiPathMatch match, JsonNode? body) {
        if (Resource(op.Area) is not { } resource) {
            return ApiWriteEviction.Global;
        }
        var tags = Targets(resource, op, match, body);
        var resources = new List<string> { HaloPsaCacheTags.Name(resource) };
        if (_dependencies.TryGetValue(op.Area, out var dependencies)) {
            foreach (var (dependency, area) in dependencies
                         .Select(d => (Dependency: d, Area: Resource(d.Area) ?? ""))
                         .Where(d => d.Area.Length > 0)) {
                var ids = dependency.IdField is { } field ? Ids(body, field) : [];
                if (ids.Count == 0 && dependency.IdField is not null && dependency.SkipWithoutId) {
                    continue;
                }
                tags.AddRange(ids.Count == 0 ? [HaloPsaCacheTags.Resource(area)] : RecordTags(area, ids));
                resources.Add(HaloPsaCacheTags.Name(area));
            }
        }
        return new ApiWriteEviction([.. tags.Distinct(StringComparer.Ordinal)], [.. resources.Distinct(StringComparer.Ordinal)]);
    }

    private static List<string> Targets(string resource, ApiOperation op, ApiPathMatch match, JsonNode? body) {
        if (EntityId(match) is { } id) {
            return [HaloPsaCacheTags.Entity(resource, id), HaloPsaCacheTags.Collection(resource)];
        }
        var collectionRoot = match.PathValues.Count == 0 && op.Path.Trim('/').Split('/').Length == 1;
        if (!collectionRoot || op.Method != "POST") {
            return [HaloPsaCacheTags.Resource(resource)];
        }
        return RecordTags(resource, Ids(body, "id"));
    }

    private static List<string> RecordTags(string resource, List<string> ids) =>
        ids.Count > MaxIdsPerWrite
            ? [HaloPsaCacheTags.Resource(resource)]
            : [HaloPsaCacheTags.Collection(resource), .. ids.Select(id => HaloPsaCacheTags.Entity(resource, id))];

    private string? Resource(string? area) {
        if (string.IsNullOrWhiteSpace(area)) {
            return null;
        }
        var resource = (_resources.TryGetValue(area, out var alias) ? alias : area).Trim();
        return resource.Length > 0 && resource.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? resource : null;
    }

    private static string? EntityId(ApiPathMatch match) =>
        match.PathValues.TryGetValue("id", out var id) ? Clean(id)
        : match.PathValues.Count == 1 ? Clean(match.PathValues.Values.First())
        : null;

    private static string? Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string> Ids(JsonNode? body, string field) =>
        [.. ApiRawAccess.Items(body).Select(i => ApiRawAccess.IdText(i[field])).OfType<string>()
            .Select(HaloPsaCacheTags.CanonicalId).Distinct(StringComparer.Ordinal)];
}
