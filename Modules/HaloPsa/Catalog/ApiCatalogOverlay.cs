using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaloPsaMcp.Modules.HaloPsa.Catalog;

/// <summary>Hand-maintained corrections and additions applied on top of the instance's OpenAPI spec.</summary>
internal sealed class ApiCatalogOverlay {
    internal const string ResourceName = "HaloPsaMcp.Modules.HaloPsa.Catalog.api-overlay.json";

    internal static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) }
    };

    public Dictionary<string, string> TagAliases { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> AreaSynonyms { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public OverlayScope Sensitive { get; init; } = new();
    public OverlayScope Admin { get; init; } = new();
    public List<string> SideEffectKeywords { get; init; } = [];
    /// <summary>Body properties that make HaloPSA send something when truthy; <c>*</c> globs allowed.</summary>
    public List<string> SideEffectBodyFlags { get; init; } = [];
    /// <summary>Areas whose reads are cached in the reference tier.</summary>
    public List<string> ReferenceAreas { get; init; } = [];
    /// <summary>Areas whose cache tags are another area's, for records HaloPSA stores as that area's.</summary>
    public Dictionary<string, string> CacheResources { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Other areas whose cached reads a write to an area also evicts.</summary>
    public Dictionary<string, List<OverlayWriteDependency>> WriteDependencies { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<OverlayTierOverride> TierOverrides { get; init; } = [];
    public List<OverlayPattern> Blocked { get; init; } = [];
    public List<OverlayParameterGroup> ExtraParameters { get; init; } = [];
    public Dictionary<string, string> WrapperKeys { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> CommonFields { get; init; } = [];
    public List<OverlayOperation> OffSpec { get; init; } = [];

    /// <summary>SHA-256 of the overlay source, so a changed overlay rebuilds cached catalogs.</summary>
    [JsonIgnore]
    public string Hash { get; private set; } = "";

    internal static ApiCatalogOverlay LoadEmbedded() {
        using var stream = typeof(ApiCatalogOverlay).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Parse(buffer.ToArray());
    }

    internal static ApiCatalogOverlay Parse(ReadOnlySpan<byte> json) {
        var overlay = JsonSerializer.Deserialize<ApiCatalogOverlay>(json, JsonOptions)
            ?? throw new InvalidOperationException("API catalog overlay is empty.");
        overlay.Hash = Convert.ToHexStringLower(SHA256.HashData(json));
        return overlay;
    }
}

internal sealed class OverlayScope {
    public List<string> Areas { get; init; } = [];
    public List<string> Paths { get; init; } = [];
}

internal sealed class OverlayWriteDependency {
    public string Area { get; init; } = "";
    /// <summary>Body field holding the dependent record's id; without one, all of the area's entries are evicted.</summary>
    public string? IdField { get; init; }
    /// <summary>Evict nothing for this dependency when no body item sets <see cref="IdField"/>.</summary>
    public bool SkipWithoutId { get; init; }
}

internal sealed class OverlayPattern {
    public string Pattern { get; init; } = "";
    public string? Reason { get; init; }
}

internal sealed class OverlayTierOverride {
    public string Pattern { get; init; } = "";
    public ApiRiskTier Tier { get; init; }
}

internal sealed class OverlayParameter {
    public string Name { get; init; } = "";
    public string In { get; init; } = "query";
    public string Type { get; init; } = "string";
    public bool Required { get; init; }
    public string? Description { get; init; }
}

internal sealed class OverlayParameterGroup {
    public List<string> Ops { get; init; } = [];
    public List<OverlayParameter> Parameters { get; init; } = [];
}

internal sealed class OverlayOperation {
    public string Method { get; init; } = "GET";
    public string Path { get; init; } = "";
    public string Area { get; init; } = "";
    public string? Summary { get; init; }
    public ApiBodyKind Body { get; init; }
    public List<OverlayParameter> Parameters { get; init; } = [];
    public string? WrapperKey { get; init; }
    public string? Note { get; init; }
}
